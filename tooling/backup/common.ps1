#Requires -Version 7
# Shared helpers for backup.ps1 / restore.ps1. Dot-sourced, not run directly.
#
# PostgreSQL tools run either on this host (pg_dump/pg_restore/psql on PATH) or, with
# -PgContainer, inside a Docker container via `docker exec`. The password is never put
# on a command line: set $env:PGPASSWORD (or use a .pgpass file) before running.

function Invoke-PgTool {
    <# Runs a PostgreSQL client tool against the configured database and returns its stdout. #>
    param(
        [Parameter(Mandatory)][hashtable]$Pg,
        [Parameter(Mandatory)][string]$Tool,
        [string[]]$Arguments = @(),
        [string]$StdIn,
        [switch]$NoDatabase
    )
    $conn = @('-h', $Pg.Host, '-p', "$($Pg.Port)", '-U', $Pg.User)
    if (-not $NoDatabase) { $conn += @('-d', $Pg.Database) }

    if ($Pg.Container) {
        # -e PGPASSWORD without a value forwards the variable from this process.
        $cmd = @('exec', '-i', '-e', 'PGPASSWORD', $Pg.Container, $Tool) + $conn + $Arguments
        $out = if ($PSBoundParameters.ContainsKey('StdIn')) { $StdIn | docker @cmd } else { docker @cmd }
    }
    else {
        $out = if ($PSBoundParameters.ContainsKey('StdIn')) { $StdIn | & $Tool @conn @Arguments } else { & $Tool @conn @Arguments }
    }
    if ($LASTEXITCODE -ne 0) { throw "$Tool failed with exit code $LASTEXITCODE." }
    return $out
}

function Invoke-PgQuery {
    <# Runs SQL through psql (stdin, so :'var' interpolation works) and returns unaligned, tab-separated rows. #>
    param([hashtable]$Pg, [string]$Sql, [hashtable]$Variables = @{})
    $vars = foreach ($k in $Variables.Keys) { '-v'; "$k=$($Variables[$k])" }
    Invoke-PgTool -Pg $Pg -Tool psql -Arguments (@('-X', '-q', '-A', '-t', '-F', "`t", '-v', 'ON_ERROR_STOP=1') + $vars) -StdIn $Sql
}

function Get-ChunkStores {
    <# Every chunk store the database knows about, with its on-disk root. #>
    param([hashtable]$Pg)
    $rows = Invoke-PgQuery -Pg $Pg -Sql 'SELECT "Id", "Name", "BackendSettings"::text FROM "ChunkStores" ORDER BY "Name";'
    foreach ($row in @($rows | Where-Object { $_ })) {
        $id, $name, $json = $row -split "`t", 3
        $settings = $json | ConvertFrom-Json -AsHashtable
        # Stored camelCase ("path"); the server reads it case-insensitively, so accept either.
        $path = $settings['path'] ?? $settings['Path']
        if (-not $path) { throw "Chunk store '$name' ($id) has no local path in BackendSettings: $json" }
        [pscustomobject]@{ Id = $id; Name = $name; Path = $path; Type = $settings['$type'] }
    }
}

function Stop-BinStashService {
    param([string]$Name)
    Write-Host "Stopping service '$Name'..." -ForegroundColor Cyan
    if ($IsWindows) {
        Stop-Service -Name $Name -ErrorAction Stop
        (Get-Service -Name $Name).WaitForStatus('Stopped', [TimeSpan]::FromMinutes(5))
    }
    else {
        systemctl stop $Name
        if ($LASTEXITCODE -ne 0) { throw "systemctl stop $Name failed." }
        $state = systemctl is-active $Name
        if ($state -eq 'active') { throw "Service $Name is still active after stop." }
    }
}

function Start-BinStashService {
    param([string]$Name)
    Write-Host "Starting service '$Name'..." -ForegroundColor Cyan
    if ($IsWindows) { Start-Service -Name $Name -ErrorAction Stop }
    else {
        systemctl start $Name
        if ($LASTEXITCODE -ne 0) { throw "systemctl start $Name failed." }
    }
}

# The server's per-store lock file and its informational holder file (StoreLock.cs). They carry
# no data: a backup never copies them, and the restored store gets fresh ones on first start.
$StoreLockFiles = @('.binstash.lock', '.binstash.lock.owner')

function Lock-ChunkStore {
    <#
        Takes the store's exclusive lock, exactly as the server does, and returns the open handle.
        Fails if a server (or anything else that uses the lock) still holds the store, which
        turns "I thought it was stopped" into an error instead of an inconsistent backup. Holding
        it for the copy also keeps a server from starting on the store mid-copy. Close the
        returned handle with Unlock-ChunkStore. Never deletes the lock file.
    #>
    param([Parameter(Mandatory)][string]$Root)
    $path = Join-Path $Root $StoreLockFiles[0]
    try {
        # FileShare.None: a share-mode lock on Windows, flock(LOCK_EX|LOCK_NB) on Linux/macOS.
        return [IO.FileStream]::new($path, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    }
    catch {
        $owner = Join-Path $Root $StoreLockFiles[1]
        $holder = if (Test-Path -LiteralPath $owner) { (Get-Content -LiteralPath $owner -Raw -ErrorAction SilentlyContinue) } else { $null }
        throw "Chunk store '$Root' is locked by a running process$(if ($holder) { " ($($holder.Trim()))" }). Stop the BinStash server first. ($($_.Exception.Message))"
    }
}

function Unlock-ChunkStore {
    param($Handle)
    if ($Handle) { $Handle.Dispose() }
}

function Get-TreeManifest {
    <# SHA-256 + size of every file under $Root, keyed by '/'-separated relative path. #>
    param([string]$Root, [string[]]$ExcludeTopLevel = @(), [string[]]$ExcludeTopLevelFiles = @())
    $result = [ordered]@{}
    if (-not (Test-Path -LiteralPath $Root)) { return $result }
    $rootFull = (Resolve-Path -LiteralPath $Root).ProviderPath
    Get-ChildItem -LiteralPath $rootFull -Recurse -File -Force | Sort-Object FullName | ForEach-Object {
        $rel = [IO.Path]::GetRelativePath($rootFull, $_.FullName).Replace('\', '/')
        if ($ExcludeTopLevel | Where-Object { $rel.StartsWith("$_/", [StringComparison]::OrdinalIgnoreCase) }) { return }
        if ($ExcludeTopLevelFiles | Where-Object { $rel -eq $_ }) { return }
        $result[$rel] = [ordered]@{ size = $_.Length; sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
    }
    return $result
}

function Compare-TreeManifest {
    <# Returns a list of human-readable differences between two manifests (empty = identical). #>
    param($Expected, $Actual)
    $diff = [System.Collections.Generic.List[string]]::new()
    foreach ($k in $Expected.Keys) {
        if (-not $Actual.Contains($k)) { $diff.Add("missing: $k"); continue }
        if ($Expected[$k].sha256 -ne $Actual[$k].sha256) { $diff.Add("hash mismatch: $k") }
    }
    foreach ($k in $Actual.Keys) { if (-not $Expected.Contains($k)) { $diff.Add("unexpected: $k") } }
    return , $diff
}
