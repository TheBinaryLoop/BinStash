#Requires -Version 7
<#
.SYNOPSIS
    Restores a backup made by backup.ps1 into an EMPTY database and EMPTY chunk-store folders.

.DESCRIPTION
    Refuses to overwrite anything. The steps:

      1. verify the backup against its manifest (dump hash + every chunk-store file hash),
      2. check the target database has no tables and every target store folder is absent or empty,
      3. pg_restore the dump (--no-owner --no-privileges: objects end up owned by -PgUser),
      4. copy every chunk store to its target folder and verify the hashes again,
      5. repoint a store's path in the database when it is restored somewhere else,
      6. print the config files to put back; start the service only with -StartService.

    The BinStash server must NOT be running against the target database while this runs: on
    start it applies migrations and, on an empty database, creates a fresh setup code. Restore
    first, start afterwards.

    By default each store goes back to the path it had. Move stores with -StoreRoot (each store
    becomes <StoreRoot>/<original folder name>) or -StorePath @{ '<store id or name>' = '<path>' }.

.EXAMPLE
    $env:PGPASSWORD = '...'
    pwsh tooling/backup/restore.ps1 -BackupPath /var/backups/binstash/binstash-20261210-020000Z `
        -PgHost db01 -PgDatabase binstash -PgUser binstash -StoreRoot /data/binstash
#>
param(
    [Parameter(Mandatory)][string]$BackupPath,
    [string]$PgHost = 'localhost',
    [int]$PgPort = 5432,
    [Parameter(Mandatory)][string]$PgDatabase,
    [Parameter(Mandatory)][string]$PgUser,
    [string]$PgContainer,
    [string]$StoreRoot,
    [hashtable]$StorePath = @{},
    [string]$ServiceName,
    [switch]$StartService
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')

$pg = @{ Host = $PgHost; Port = $PgPort; Database = $PgDatabase; User = $PgUser; Container = $PgContainer }
$manifestPath = Join-Path $BackupPath 'manifest.json'
if (-not (Test-Path -LiteralPath $manifestPath)) { throw "No manifest.json in '$BackupPath' (an unfinished *.partial backup is not restorable)." }
$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json -AsHashtable

# --- 1. verify the backup itself ---------------------------------------------------
Write-Host 'Verifying backup contents...' -ForegroundColor Cyan
$dumpFile = Join-Path $BackupPath $manifest.database.file
if ((Get-FileHash -LiteralPath $dumpFile -Algorithm SHA256).Hash -ne $manifest.database.sha256) { throw 'Database dump hash does not match the manifest.' }
foreach ($s in $manifest.chunkStores) {
    $diff = Compare-TreeManifest -Expected $s.files -Actual (Get-TreeManifest -Root (Join-Path $BackupPath $s.dir))
    if ($diff.Count) { throw "Backup copy of store '$($s.name)' is damaged:`n  $($diff -join "`n  ")" }
}
Write-Host "  dump + $($manifest.chunkStores.Count) store(s) verified (backup from $($manifest.createdUtc), last migration $($manifest.database.lastMigration))." -ForegroundColor Green

# --- 2. refuse to overwrite ----------------------------------------------------------
if ($ServiceName) {
    $running = if ($IsWindows) { (Get-Service -Name $ServiceName).Status -ne 'Stopped' } else { (systemctl is-active $ServiceName) -eq 'active' }
    if ($running) { throw "Service '$ServiceName' is running. Stop it before restoring." }
}
$tables = (Invoke-PgQuery -Pg $pg -Sql "SELECT count(*) FROM pg_tables WHERE schemaname NOT IN ('pg_catalog', 'information_schema');") -join ''
if ([int]$tables -ne 0) { throw "Target database '$PgDatabase' is not empty ($tables tables). Restore needs a freshly created, empty database." }

$targets = foreach ($s in $manifest.chunkStores) {
    $path = $StorePath[$s.id] ?? $StorePath[$s.name]
    if (-not $path -and $StoreRoot) { $path = Join-Path $StoreRoot (Split-Path $s.originalPath -Leaf) }
    if (-not $path) { $path = $s.originalPath }
    $path = [IO.Path]::GetFullPath($path)
    if ((Test-Path -LiteralPath $path) -and (Get-ChildItem -LiteralPath $path -Force | Select-Object -First 1)) {
        throw "Target folder '$path' for store '$($s.name)' is not empty."
    }
    [pscustomobject]@{ Store = $s; Path = $path }
}

# --- 3. database ---------------------------------------------------------------------
Write-Host 'Restoring database...' -ForegroundColor Cyan
$restoreArgs = @('--no-owner', '--no-privileges', '--exit-on-error')
if ($PgContainer) {
    $tmp = '/tmp/binstash-restore.dump'
    docker cp $dumpFile "${PgContainer}:$tmp"; if ($LASTEXITCODE -ne 0) { throw 'docker cp of the dump failed.' }
    try { Invoke-PgTool -Pg $pg -Tool pg_restore -Arguments ($restoreArgs + $tmp) | Out-Null }
    finally { docker exec $PgContainer rm -f $tmp | Out-Null }
}
else {
    Invoke-PgTool -Pg $pg -Tool pg_restore -Arguments ($restoreArgs + $dumpFile) | Out-Null
}

# --- 4. chunk stores -----------------------------------------------------------------
foreach ($t in $targets) {
    $s = $t.Store
    Write-Host "Restoring chunk store '$($s.name)' to $($t.Path)..." -ForegroundColor Cyan
    $src = Join-Path $BackupPath $s.dir
    New-Item -ItemType Directory -Force -Path $t.Path | Out-Null
    foreach ($rel in $s.files.Keys) {
        $dst = Join-Path $t.Path $rel
        New-Item -ItemType Directory -Force -Path (Split-Path $dst -Parent) | Out-Null
        Copy-Item -LiteralPath (Join-Path $src $rel) -Destination $dst
    }
    $diff = Compare-TreeManifest -Expected $s.files -Actual (Get-TreeManifest -Root $t.Path -ExcludeTopLevelFiles $StoreLockFiles)
    if ($diff.Count) { throw "Restored store '$($s.name)' does not match the backup:`n  $($diff -join "`n  ")" }
    Write-Host "  $($s.files.Count) files verified." -ForegroundColor Green

    # --- 5. repoint if it moved --------------------------------------------------------
    if ($t.Path -ne $s.originalPath) {
        Write-Host "  Repointing store '$($s.name)': $($s.originalPath) -> $($t.Path)"
        $sql = @'
UPDATE "ChunkStores"
SET "BackendSettings" = jsonb_set("BackendSettings" - 'Path', '{path}', to_jsonb(:'newpath'::text))
WHERE "Id" = :'storeid'::uuid;
'@
        Invoke-PgQuery -Pg $pg -Sql $sql -Variables @{ newpath = $t.Path; storeid = $s.id } | Out-Null
    }
}

# Read back what the server will see.
$actual = @(Get-ChunkStores -Pg $pg)
foreach ($t in $targets) {
    $row = $actual | Where-Object Id -eq $t.Store.id
    if (-not $row -or $row.Path -ne $t.Path) { throw "Store '$($t.Store.name)' path in the database is '$($row.Path)', expected '$($t.Path)'." }
}
Write-Host 'Database chunk-store paths match the restored folders.' -ForegroundColor Green

# --- 6. what is left for the operator ------------------------------------------------
Write-Host ''
Write-Host 'Restore complete. Before starting the server:' -ForegroundColor Green
if ($manifest.configFiles.Count) {
    Write-Host "  - put back the config files from $(Join-Path $BackupPath 'config'):"
    foreach ($k in $manifest.configFiles.Keys) { Write-Host "      $k  (was $($manifest.configFiles[$k]))" }
}
Write-Host '  - point ConnectionStrings:BinStashDb at the restored database'
Write-Host '  - make sure Storage:AllowedRootPath contains the restored store folder(s)'
Write-Host '  - on Linux: chown -R the store folder(s) to the service user'

if ($StartService) {
    if (-not $ServiceName) { throw '-StartService needs -ServiceName.' }
    Start-BinStashService -Name $ServiceName
}
