# Backup and restore

How to back up a single-node BinStash instance (PostgreSQL + local-folder chunk store) and bring
it back, on the same machine or a new one. Scripts: [`tooling/backup/`](../tooling/backup).

**Short version:** stop the server, `pg_dump` the database, copy every chunk-store folder, start
the server. `tooling/backup/backup.ps1` does exactly that and verifies every copied byte.
Restore goes into an empty database and empty folders *before* the server is started.

---

## 1. What has to be backed up

| What | Where | Why it matters |
|------|-------|----------------|
| **PostgreSQL database** | `ConnectionStrings:BinStashDb` | Tenants, users, repos, releases, the chunk/file-definition catalogue, GC tombstones, API keys (hashed), audit log, instance settings (`DbConfigurationSource`), the tenancy mode, the **ASP.NET Data Protection key ring** (`PersistKeysToDbContext`, `Program.cs`), and the **chunk-store root path** (`ChunkStores."BackendSettings"`, jsonb). |
| **Every chunk-store root folder** | the `path` in each `ChunkStores` row (e.g. `/opt/binstash`) | `Chunks/` and `FileDefs/` pack files (`*.pack`), their LSM index (`*.log`, `*.seg-NNN.idx`, `*.seg-NNN.bloom`), `*.retired` and `*.sealed` markers, and `Releases/<3 hex>/<hash>.rdef` release definitions. |
| **Config outside the database** | `appsettings.json` / `appsettings.Production.json`, the systemd unit or service environment, env files | `Auth:Jwt:Key` (JWT signing key) and `Auth:Jwt:Issuer` if set, the connection string, `Storage:AllowedRootPath`, Kestrel/TLS settings and certificate, `BINSTASH_BILLING_PLUGIN_PATH` and the plugin itself, if one is used. None of this is in the database. |

Not needed: the `.gc` folder inside a store root. It is scratch space for GC mark spills and
footprint runs (`ObjectStore.GcWorkingDirectory`, `ChunkStoreGcService` and
`TenantFootprintCalculator` write `run-<id>` folders there). GC *quarantine* is not a folder:
it is the `ChunkStoreGcTombstones` table, and the bytes stay in the packs, so both are captured
anyway. The backup script skips `.gc` by default. `-IncludeGcScratch` keeps it.

Also not needed: the store lock files `.binstash.lock` and `.binstash.lock.owner` in each store
root (`Infrastructure/Storage/Durability/StoreLock.cs`). The server holds an exclusive OS lock on
`.binstash.lock` for as long as it runs, so a second server cannot open the same store; the
`.owner` file only says, for operators, which process holds it. They contain no data. The
backup script never copies them, and before copying a store it **takes that same lock itself**:
if a server still holds the store, the backup stops with an error naming the holder instead of
copying a live store, and while the copy runs no server can open it. A lock file that does end
up in a restored folder (e.g. a manual copy) is harmless: only a live process holding the OS
lock blocks anyone, never the file's presence. Leftover `*.bstmp` files in `Releases/` are
release definitions whose write was interrupted; the server deletes them when it opens the store.

**Treat the backup as a secret.** It holds the JWT signing key, the Data Protection keys
(they decrypt auth cookies and Identity tokens), the DB credentials, and every tenant's data.
Encrypt it at rest and restrict access the same way as the production server.

What happens if a piece is missing:

- **No JWT key:** issued access tokens stop validating and everyone has to log in again. API keys
  are hashed in the DB and keep working. Not data loss, but plan for it.
- **No Data Protection keys:** not possible on its own, they are in the dump.
- **No chunk-store folder:** the catalogue references bytes that do not exist and releases cannot
  be downloaded. This is data loss.
- **No database:** the packs are content-addressed but carry no tenants, repos, releases or
  names. The data is effectively lost.

---

## 2. Why the server must be stopped (consistency analysis)

The database and the store have to be captured at the same instant. The code gives no way to
pause writers, so the only provably consistent option is to stop the process. This is what the
code guarantees and what it does not:

**What makes the offline copy correct**

- Every pack append is flushed to disk before it is indexed: `dataStream.Flush(flushToDisk: true)`
  and then `AppendLogEntry(...)`, which is also fsync'd (`IndexedPackFileHandler.WriteIndexedDataAsync`,
  `AppendLogEntry`). Once the process has exited, the files on disk are the whole state. Nothing
  is held only in memory.
- Release definitions (`.rdef`) are written to a temp file, fsync'd, renamed into place and the
  directory fsync'd before the release row is committed (`ObjectStore.WriteReleasePackageAsync`,
  `Storage/Durability/DurableFile.cs`), and every read re-checks them against their BLAKE3
  content address. A copied `.rdef` that was damaged in transit is refused, not misread.
- Ingest writes bytes to the store **before** committing the catalogue rows
  (`IngestSessionEndpoints`: `StoreChunkAsync` / `StoreFileDefinitionAsync` /
  `StoreReleasePackageAsync` come before `SaveChangesAsync`). So the safe direction of any skew
  is "store ⊇ database". Extra bytes with no row are harmless: a later upload of the same chunk
  is deduplicated and the row gets written then (see the comment on `WriteIndexedDataAsync`).
- The store holds no absolute paths. Every file is addressed relative to the root, which is why
  a store can be restored somewhere else and repointed with one row update.

**Why a live copy (server running) is not safe**

There is no maintenance or read-only mode in the server. Ingest, GC and release upgrade can all
run at any time, and:

1. **Windows will not copy open files.** The current pack and the index log are held open for
   writing with `FileShare.Read` (`IndexedPackFileHandler` ~L318 and ~L1691). A plain copy fails
   with a sharing violation. Only a VSS snapshot gets around that.
2. **The index can get ahead of the packs in the copy.** If the copier reads a bucket's `.log`
   after its `.pack`, the log can point past the end of the copied pack. After restore, the
   dedup fast path (`TryFindInIndex`) then reports a chunk as already present when its bytes are
   not there. A re-upload would be silently skipped, and that is corruption.
   (Since 2026-12-11 the consequence is milder. Opening the bucket drops a log record that points
   past the pack end. The next publish of the content reports the chunk missing, and the upload
   stores it again instead of deduplicating; see data-integrity-assessment.md, F13 and F14. A live
   copy is still not a supported backup.)
3. **Files are deleted underneath the copy.** GC copy-forward compaction retires and later
   unlinks pack files (`PurgeObsoletePacksAsync`, `.retired` markers). LSM compaction deletes
   merged segments (`CompactLevelAsync`). GC deletes unreferenced `.rdef` files
   (`ChunkStoreGcService.SweepReleasePackagesAsync`), and release upgrade deletes the old `.rdef`
   (`ReleaseUpgradeService` ~L289). If the dump was taken before one of these deletions and the
   folder copy after it, the restored database references files that the backup does not have.
4. **Segment indexes are memory-mapped** (`SortedIndexSegment`, `MemoryMappedFile.CreateFromFile`)
   and get swapped and deleted during compaction.

So "dump first, then copy" lowers the risk but does not remove it. Do not run live backups.
Turning off the GC schedule (`ChunkStoreGc:Schedule:Enabled`, which is off by default) is not
enough either: a manual GC, a release upgrade, a release-definition rewrite, or plain ingest
(points 1 and 2) can still run.

**Filesystem snapshots** (LVM, ZFS, btrfs, VSS) are a possible future live variant. They need an
atomic snapshot of **both** the Postgres data directory and the store, or a snapshot of the store
taken *after* `pg_dump` finishes, with no GC, upgrade or delete in between. Even then the index
should be rebuilt after restore (the *Rebuild* chunk-store job) because of point 2. This is
**not rehearsed and not supported**, and it is listed only so that nobody reinvents it casually.

---

## 3. Backup procedure

The script needs PowerShell 7 (`pwsh`), installed on Linux too, plus the PostgreSQL client tools
`pg_dump`, `pg_restore` and `psql`, **at least as new as the server's major version**. If
Postgres runs in Docker, pass `-PgContainer <name>` and the tools inside the container are used.

The password is never passed as an argument. Set `PGPASSWORD` in the environment or use a
`~/.pgpass` / `%APPDATA%\postgresql\pgpass.conf` file.

What the script does:

1. Reads all chunk stores (`id`, `name`, `path`) **from the database**, so no store can be
   forgotten, and checks that every path exists.
2. Stops the service (`-ServiceName`). If you stop it yourself, pass `-ServerStopped`.
3. `pg_dump -Fc` (custom format, compressed) to `db/binstash.dump`.
4. Copies each store to `stores/<store id>/`, hashing every file at the source and in the copy
   (SHA-256). Any mismatch aborts the backup.
5. Copies the `-ConfigPath` files to `config/`.
6. **Always** starts the service again, also when a step failed.
7. Writes `manifest.json` (hashes, original paths, Postgres version, last EF migration), then
   renames `binstash-<UTC stamp>.partial` to `binstash-<UTC stamp>`. A folder without
   `.partial` is a complete, verified backup.
8. `-KeepLast N` deletes all but the newest N complete backups in the destination.

Downtime is the dump time plus the copy-and-hash time of the whole store. It is roughly
proportional to the store size and limited by the disk (about 2 reads + 1 write per byte).

### Linux (systemd)

```bash
export PGPASSWORD='…'          # or ~/.pgpass
pwsh /opt/binstash-tools/backup/backup.ps1 \
  -Destination /var/backups/binstash \
  -ServiceName binstash-server \
  -PgHost db01 -PgDatabase binstash -PgUser binstash \
  -ConfigPath /srv/binstash/bin/appsettings.json,/etc/systemd/system/binstash-server.service \
  -KeepLast 7
```

Run it as root, or as a user that can stop the unit and read the store and the 0600
`appsettings.json`. Schedule it with a systemd timer, for example:

```ini
# /etc/systemd/system/binstash-backup.service
[Service]
Type=oneshot
EnvironmentFile=/etc/binstash-backup.env      # PGPASSWORD=…, mode 0600
ExecStart=/usr/bin/pwsh -NoProfile -File /opt/binstash-tools/backup/backup.ps1 -Destination /var/backups/binstash -ServiceName binstash-server -PgHost db01 -PgDatabase binstash -PgUser binstash -ConfigPath /srv/binstash/bin/appsettings.json -KeepLast 7

# /etc/systemd/system/binstash-backup.timer
[Timer]
OnCalendar=*-*-* 02:30:00
Persistent=true
[Install]
WantedBy=timers.target
```

### Windows (Windows service)

```powershell
$env:PGPASSWORD = '…'
pwsh -File C:\BinStash\tools\backup\backup.ps1 `
  -Destination E:\Backups\BinStash `
  -ServiceName BinStash `
  -PgHost localhost -PgDatabase binstash -PgUser binstash `
  -ConfigPath C:\BinStash\appsettings.json, C:\BinStash\appsettings.Production.json `
  -KeepLast 7
```

Run it elevated (stopping a service needs admin rights). Schedule it with Task Scheduler
("Run whether user is logged on or not", highest privileges). Put the password in a pgpass file
readable only by that account rather than in the task definition.

### Off-machine copy

A backup on the same disk as the store is not a backup. Copy each finished
`binstash-<stamp>` folder off the machine (restic, borg, rsync to another host, object storage).
Only copy folders **without** `.partial`. Packs are append-only and immutable once rotated, so
deduplicating backup tools (restic, borg) store successive backups very cheaply.

---

## 4. Restore procedure

Restore always goes into a **freshly created, empty database** and **absent or empty** store
folders. The script refuses anything else. Do **not** start the server against the empty
database first: on start it applies migrations and, on an empty database, creates a new setup
code. Both would get in the way of the restore.

1. Install the same BinStash server version that made the backup (the manifest records the last
   EF migration; see `__EFMigrationsHistory`). Do not start it. A newer server version also works:
   it migrates the restored schema forward on start. An older one does not.
2. Create an empty database owned by the application user:
   ```sql
   CREATE DATABASE binstash OWNER binstash;
   ```
3. Run the restore. Each store goes back to its original path, unless you move it with
   `-StoreRoot` (each store goes to `<StoreRoot>/<original folder name>`) or with
   `-StorePath @{ '<store id or name>' = '<new path>' }`.
   ```bash
   export PGPASSWORD='…'
   pwsh tooling/backup/restore.ps1 -BackupPath /var/backups/binstash/binstash-20261210-023000Z \
     -PgHost db01 -PgDatabase binstash -PgUser binstash -StoreRoot /data/binstash
   ```
   The script verifies every hash in the backup, runs `pg_restore --no-owner --no-privileges`,
   copies and re-verifies each store, and, if a store moved, updates its path in
   `ChunkStores."BackendSettings"` and reads it back to confirm.
4. Put back the config from `config/`: `appsettings*.json` (above all **`Auth:Jwt:Key`**, and `Auth:Jwt:Issuer` if it was set — a different key or issuer invalidates every access token issued before), the unit
   file or service environment, and the TLS certificate. Then adjust it for the new machine:
   - `ConnectionStrings:BinStashDb` → the restored database.
   - `Storage:AllowedRootPath` → must contain the restored store folder(s). It only gates creating
     *new* stores, but keep it truthful.
5. Linux: `chown -R <service user>: <store folder>` (the script copies as the user who ran it), and
   keep `appsettings.json` at mode 0600.
6. Start the service. Then verify (next section).

**Moving a store to a new path by hand** (no backup involved, the server is stopped):

```sql
UPDATE "ChunkStores"
SET "BackendSettings" = jsonb_set("BackendSettings" - 'Path', '{path}', to_jsonb('/new/path'::text))
WHERE "Name" = 'local';
SELECT "Name", "BackendSettings" FROM "ChunkStores";
```

The key is lower-case `path` (camelCase serialization in `ChunkStoreEntityTypeConfiguration`).
`jsonb_set` with the wrong casing silently adds a second key instead of changing the path.

---

## 5. Verifying a restore

Do these in order. Stop at the first failure.

1. **No setup code in the startup log.** If the server prints `SETUP CODE: …`, it is talking to
   an empty database, not the restored one.
2. `journalctl -u binstash-server -p err` (Linux) or the Application event log (Windows) is clean.
   On Linux, do not grep the log for "error": EF logs SQL text and gives false positives.
3. Existing users can log in. Existing API keys still work.
4. The chunk store shows up healthy in the admin UI (the store probe), with the expected
   size and chunk counts.
5. **Download a known release and compare hashes** against an independent copy of the original
   artifacts:
   ```powershell
   binstash release download -r <repo> -v <version> -f <empty dir> ...
   tar -xf <empty dir>/<version>.tar.zst -C <empty dir>/x     # bsdtar/GNU tar with zstd
   Get-FileHash -Algorithm SHA256 <extracted files>          # compare with the originals
   ```
   This is the only check that proves the bytes, and not just the metadata, came back.
6. Run the **Verify** job on the store (admin UI, chunk-store page / `verifyChunkStore`). It reads
   every pack entry, checks the index against the packs and walks every release.
   - `Completed` with no details, or only `Warning` entries (`DamagedRange … not referenced by the
     index`, `PendingTailRepair`): the store is consistent. Those ranges hold nothing any release needs.
   - `Failed`: the first entries of the job details say what to do. The job has already removed the
     catalogue rows of the objects it proved missing or damaged (`catalogueRowsRemoved`; the server log
     shows `INTEGRITY FAILURE … removed … catalogue row(s)`) and lists every affected release.
     **Republish each affected release with the same content** (any new version number), from CI or the
     original artifacts. The publish uploads exactly the damaged objects, and the store appends fresh
     copies and repoints its index. Then run Verify again; it should complete. A download of an
     affected release also removes the row of the object it fails on, but does not repair anything.
   - `catalogue row kept for …` means a confirming read failed without proving damage (a locked file,
     an I/O error, or a degraded bucket). Fix the cause (for a degraded bucket, run a Rebuild) and run
     Verify again.
   - `… kept their catalogue rows because the storage around them is not available` or `Refusing to
     remove N catalogue row(s) in one run` means the job suspects the storage, not the data (a missing
     store root or directory, or more damage than `ChunkStoreVerify:MaxCatalogueRowsRemovedPerRun`
     allows). Nothing was removed. Check that the volume is mounted and the store path is right, then
     run Verify again. Only raise the limit if the damage is confirmed to be real.
   - If the restored store has damage the source store did not, the restore itself is suspect: check
     that the restore script's hash verification (section 4, step 3) passed before republishing anything.
7. Optional: run a **Rebuild** job on the store (admin UI / `rebuildChunkStore`). It regenerates
   every bucket index from the packs and reports any bucket it cannot read.

**Rehearse a restore at least once before relying on the backups, and then regularly** (for
example quarterly, and after every upgrade that changes storage or schema), onto a scratch machine
or VM. Until a restore has been done, assume it does not work.

---

## 6. Schedule, retention, RPO and RTO

Suggested starting point for a pilot:

- **Nightly** offline backup in a low-traffic window (the timer above), `-KeepLast 7` locally.
- The finished folder copied off-machine every night. Keep 7 dailies, 4 weeklies and 3 monthlies
  off-machine.
- An extra manual backup **before every upgrade** that carries an EF migration, because migrations
  run automatically on start and have no down-path.
- **Garbage collection** (safe to schedule since 2026-12-12; see data-integrity-assessment.md):
  - Set its start window (`ChunkStoreGc:Schedule:WindowStartHourUtc`/`WindowEndHourUtc`) so a run
    does not overlap the backup window. The backup stops the server; a stopped run restarts from
    scratch on the next start, which is safe but wastes the work.
  - Keep `ChunkStoreGc:RetentionWindow` (24 h by default) well inside the backup retention. That
    way, everything a run quarantines can still be brought back from the database while it is
    also in a backup. Runs refuse a retention below `ChunkStoreGc:MinimumRetentionWindow` (24 h
    by default, never below 1 h).
  - After a restore, keep GC off until the Verify job has completed (section 5).
  - On upgrade: a stored retention below the floor makes every run fail with a message saying
    so. Raise it, or lower `ChunkStoreGc:MinimumRetentionWindow` (never below 1 h).
- Alert when the newest complete backup is older than 26 h. `.partial` folders that are left
  behind mean a run failed: investigate and then delete them.

What that gives you, stated honestly:

- **RPO** (data you can lose) = the time since the last good backup, so up to 24 h with nightly
  backups. Everything published after the last backup is gone and has to be published again from
  CI. There is no point-in-time recovery: WAL archiving would cover the database but not the
  store, and the two cannot be replayed together.
- **RTO** (time to be back) ≈ provisioning + copying the backup back + `pg_restore` + store copy
  and hash. That is roughly 2× the time to read the whole store from the backup medium, plus
  minutes for the database. Measure it during a rehearsal. Do not guess.
- **Backup window downtime** ≈ dump + copy + hash of the whole store, every night. It grows
  linearly with the store. When that becomes too long, the next step is a filesystem-snapshot
  variant (section 2), which needs its own rehearsal first.

---

## 7. Limits

- Single node, local-folder stores only (the only backend implemented). Object storage
  (Phase 3) will need its own procedure.
- Full copies every time. The script does not do incremental copies. Use a deduplicating off-site
  tool to keep storage costs down.
- The backup needs free space equal to the database dump plus the whole store.
- Only the offline procedure is supported. Live and snapshot variants are not.
- **Rehearsed end to end on 2026-12-10** (Windows 11, dev harness `tooling/dev-instance`,
  Postgres 17.10 in Docker via `-PgContainer`, server built from master + the 10.0.16 package fix):
  1. Set up the instance and published four releases (two random-content releases, one 12 MB file
     plus a byte-identical duplicate, a 3 MB file, small and text files; 229 chunks,
     6 file definitions).
  2. Downloaded and verified the releases, then stopped the server.
  3. `backup.ps1 -ServerStopped`: 466 store files, 16.6 MB, all hash-verified, 14 s.
  4. `down.ps1`: container, volume and store folder deleted (checked).
  5. Started Postgres only and ran `restore.ps1 -StoreRoot …/storage/restored`, so the store moved
     and its path was repointed in the database: 3.7 s.
  6. Started the server. There was no new setup code and no migrations to apply. The row counts
     were identical (4 releases, 229 chunks, 6 file definitions, 1 user, 1 Data Protection key).
  7. Downloaded releases 2.0.0 and 2.0.1, extracted them, and compared SHA-256 against the
     originals: **11/11 files match**.
  8. A JWT issued before the backup was still accepted (the same signing key was restored).
  9. Re-publishing identical content after the restore uploaded **0** chunks, so the catalogue
     and the store agree.
- Not rehearsed yet: the systemd/Linux path (service stop and start via `-ServiceName`, `chown`,
  host `pg_dump`) and the Windows-service `-ServiceName` path. Both use the same code. Do one
  rehearsal on the actual pilot host before relying on it.
