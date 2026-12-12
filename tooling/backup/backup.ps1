#Requires -Version 7
<#
.SYNOPSIS
    Takes a consistent, offline backup of a BinStash instance: PostgreSQL + every chunk store + config.

.DESCRIPTION
    The database and the chunk stores must be captured at the same instant, and the server gives
    no way to pause ingest or garbage collection, so the BinStash server is STOPPED for the whole
    backup (see docs/backup-and-restore.md for why a live copy is not safe). The steps:

      1. read the chunk-store list (id, name, root path) from the database,
      2. stop the service (or require -ServerStopped if you stop it yourself),
      3. pg_dump -Fc the database,
      4. copy every chunk-store root, hashing source and copy (the .gc scratch dir and the
         store lock files are skipped). Each store's lock is taken first, as the server takes it:
         if a server still holds the store, the backup fails instead of copying a live store,
      5. copy the config files you name (appsettings.json, env file, unit file, ...),
      6. start the service again (always, also on failure),
      7. write manifest.json and rename <name>.partial -> <name>.

    A folder without the .partial suffix is a complete, verified backup.

    The backup contains the JWT signing key, the connection string and the Data Protection
    key ring. Store it with the same care as the production server.

.EXAMPLE
    # Linux, systemd unit, Postgres client tools on PATH
    $env:PGPASSWORD = '...'
    pwsh tooling/backup/backup.ps1 -Destination /var/backups/binstash -ServiceName binstash-server `
        -PgHost db01 -PgDatabase binstash -PgUser binstash `
        -ConfigPath /srv/binstash/bin/appsettings.json, /etc/systemd/system/binstash-server.service -KeepLast 7

.EXAMPLE
    # Windows service
    pwsh tooling/backup/backup.ps1 -Destination E:\Backups\BinStash -ServiceName BinStash `
        -PgHost localhost -PgDatabase binstash -PgUser binstash -ConfigPath 'C:\BinStash\appsettings.json'
#>
param(
    [Parameter(Mandatory)][string]$Destination,
    [string]$ServiceName,
    [switch]$ServerStopped,
    [string]$PgHost = 'localhost',
    [int]$PgPort = 5432,
    [Parameter(Mandatory)][string]$PgDatabase,
    [Parameter(Mandatory)][string]$PgUser,
    [string]$PgContainer,
    [string[]]$ConfigPath = @(),
    [int]$KeepLast = 0,
    [switch]$IncludeGcScratch
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')

if (-not $ServiceName -and -not $ServerStopped) {
    throw 'Pass -ServiceName so the script can stop the server, or stop it yourself and pass -ServerStopped.'
}
$pg = @{ Host = $PgHost; Port = $PgPort; Database = $PgDatabase; User = $PgUser; Container = $PgContainer }
# `pwsh -File` (systemd, Task Scheduler) passes "a,b" as one string; accept both forms.
$ConfigPath = @($ConfigPath | ForEach-Object { $_ -split ',' } | ForEach-Object Trim | Where-Object { $_ })

# --- 1. what to back up (read before stopping, so a bad connection fails fast) -----
$stores = @(Get-ChunkStores -Pg $pg)
Write-Host "Chunk stores in the database: $($stores.Count)" -ForegroundColor Cyan
foreach ($s in $stores) {
    Write-Host "  $($s.Name)  $($s.Id)  $($s.Path)"
    if (-not (Test-Path -LiteralPath $s.Path)) { throw "Chunk store '$($s.Name)' root '$($s.Path)' does not exist on this machine." }
}
foreach ($c in $ConfigPath) { if (-not (Test-Path -LiteralPath $c)) { throw "Config path '$c' does not exist." } }

$stamp = (Get-Date).ToUniversalTime().ToString('yyyyMMdd-HHmmss') + 'Z'
$name = "binstash-$stamp"
New-Item -ItemType Directory -Force -Path $Destination | Out-Null
$work = Join-Path $Destination "$name.partial"
New-Item -ItemType Directory -Path $work | Out-Null

$excluded = if ($IncludeGcScratch) { @() } else { @('.gc') }
$stopped = $false
$manifest = [ordered]@{
    format         = 1
    createdUtc     = (Get-Date).ToUniversalTime().ToString('o')
    hostName       = [Environment]::MachineName
    database       = [ordered]@{ name = $PgDatabase; file = 'db/binstash.dump' }
    chunkStores    = @()
    excludedDirs   = $excluded
    excludedFiles  = $StoreLockFiles
    configFiles    = [ordered]@{}
}

try {
    # --- 2. quiesce: the server must not be running --------------------------------
    if ($ServiceName) { Stop-BinStashService -Name $ServiceName; $stopped = $true }
    else { Write-Warning 'Assuming the BinStash server is stopped (-ServerStopped). A running server makes this backup inconsistent.' }

    # --- 3. database --------------------------------------------------------------
    Write-Host 'Dumping database...' -ForegroundColor Cyan
    New-Item -ItemType Directory -Path (Join-Path $work 'db') | Out-Null
    $dumpFile = Join-Path $work 'db/binstash.dump'
    if ($PgContainer) {
        # Write inside the container, then docker cp: binary output never passes through a pipe.
        $tmp = "/tmp/binstash-$stamp.dump"
        Invoke-PgTool -Pg $pg -Tool pg_dump -Arguments @('-Fc', '-f', $tmp) | Out-Null
        docker cp "${PgContainer}:$tmp" $dumpFile; if ($LASTEXITCODE -ne 0) { throw 'docker cp of the dump failed.' }
        docker exec $PgContainer rm -f $tmp | Out-Null
    }
    else {
        Invoke-PgTool -Pg $pg -Tool pg_dump -Arguments @('-Fc', '-f', $dumpFile) | Out-Null
    }
    $manifest.database.sha256        = (Get-FileHash -LiteralPath $dumpFile -Algorithm SHA256).Hash
    $manifest.database.serverVersion = (Invoke-PgQuery -Pg $pg -Sql 'SHOW server_version;') -join ''
    $manifest.database.lastMigration = (Invoke-PgQuery -Pg $pg -Sql 'SELECT max("MigrationId") FROM "__EFMigrationsHistory";') -join ''

    # --- 4. chunk stores ----------------------------------------------------------
    foreach ($s in $stores) {
        Write-Host "Copying chunk store '$($s.Name)' from $($s.Path)..." -ForegroundColor Cyan
        $target = Join-Path $work "stores/$($s.Id)"
        New-Item -ItemType Directory -Force -Path $target | Out-Null

        # Proves no server holds the store (fails otherwise) and keeps one from opening it mid-copy.
        $storeLock = Lock-ChunkStore -Root $s.Path
        try {
            $source = Get-TreeManifest -Root $s.Path -ExcludeTopLevel $excluded -ExcludeTopLevelFiles $StoreLockFiles
            foreach ($rel in $source.Keys) {
                $dst = Join-Path $target $rel
                New-Item -ItemType Directory -Force -Path (Split-Path $dst -Parent) | Out-Null
                Copy-Item -LiteralPath (Join-Path $s.Path $rel) -Destination $dst
            }
        }
        finally { Unlock-ChunkStore $storeLock }
        $copy = Get-TreeManifest -Root $target
        $diff = Compare-TreeManifest -Expected $source -Actual $copy
        if ($diff.Count) { throw "Copy of '$($s.Name)' does not match its source:`n  $($diff -join "`n  ")" }

        $bytes = ($source.Values | ForEach-Object { $_.size } | Measure-Object -Sum).Sum
        Write-Host "  $($source.Count) files, $bytes bytes, verified." -ForegroundColor Green
        $manifest.chunkStores += [ordered]@{ id = $s.Id; name = $s.Name; originalPath = $s.Path; dir = "stores/$($s.Id)"; files = $source }
    }

    # --- 5. config / secrets outside the database ---------------------------------
    if ($ConfigPath) {
        $cfgDir = Join-Path $work 'config'
        New-Item -ItemType Directory -Path $cfgDir | Out-Null
        foreach ($c in $ConfigPath) {
            $leaf = Split-Path $c -Leaf
            Copy-Item -LiteralPath $c -Destination (Join-Path $cfgDir $leaf) -Recurse
            $manifest.configFiles[$leaf] = (Resolve-Path -LiteralPath $c).ProviderPath
        }
    }
}
finally {
    # --- 6. always bring the service back ----------------------------------------
    if ($stopped) { Start-BinStashService -Name $ServiceName }
}

# --- 7. seal -----------------------------------------------------------------------
$manifest | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $work 'manifest.json') -Encoding utf8
$final = Join-Path $Destination $name
Move-Item -LiteralPath $work -Destination $final
Write-Host "Backup complete: $final" -ForegroundColor Green

if ($KeepLast -gt 0) {
    Get-ChildItem -LiteralPath $Destination -Directory -Filter 'binstash-*' |
        Where-Object { $_.Name -notlike '*.partial' } |
        Sort-Object Name -Descending | Select-Object -Skip $KeepLast |
        ForEach-Object { Write-Host "Pruning old backup $($_.Name)"; Remove-Item -LiteralPath $_.FullName -Recurse -Force }
}
