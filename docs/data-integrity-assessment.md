# BinStash data-integrity assessment

## Status update — 2026-12-12 (garbage collection)

This section records the change that closes the garbage-collection findings F07, F08, F09 and
F21, on top of `9758637` (`feature/pilot-readiness`, PR #73). It is uncommitted at the time of
writing. The 2026-12-11 status below is kept; its rows for these four findings are updated.

### Summary

| State | Count | Findings |
|---|---|---|
| Fixed | 20 | F01, F02, F03, F04, F06, F07, F08, F09, F10, F11, F12, F13, F14, F15, F16, F17, F21, F22, F26, F27 |
| Partly fixed | 4 | F05, F18, F19, F23 |
| Open | 2 | F20, F24 |
| Not a defect | 1 | F25 (no delete API; unchanged) |

### The invariant

An object is quarantined or reclaimed only if, at the moment of that decision:
- it is not marked from a release the run read, **and**
- it is not named by a release finalized since the run started, or being finalized, **and**
- no ingest step that stored it is still to commit its catalogue row.

Liveness is decided by the release graph (mark set plus late roots), never by the catalogue row.
A referenced object without a row is therefore never quarantined or reclaimed. None of this
depends on timing; retention and the ingest barrier only decide whether a publish must retry,
never whether data survives.

### How it is enforced

**Per-store ingest/GC gate** (`GcIngestCoordinator`, new). One server process per store is
enforced by the store lock, so an in-process reader–writer gate is enough.
- Shared: every ingest step from the store write to the commit of its rows and quarantine lifts.
  - REST chunk upload: `IngestSessionEndpoints.cs:499`. Chunk batch: `:602`. File-definition
    batch: `:344`.
  - gRPC: per 64-chunk batch (`IngestGrpcService.cs:371`) and per file-definition message
    (`:193`). Rows are now committed per batch instead of once at the end of the stream, so the
    gate is held for one batch, not for the whole stream.
- Exclusive: only the collector's per-bucket decisions. That is quarantining one bucket's
  candidates (`ChunkStoreGcService.cs:644`) and condemning one bucket's expired tombstones
  (`:866`). Buckets without candidates take no lock.
- Writer-preferring, so continuous ingest cannot starve a decision. Ingest waits at most for one
  bucket's decision, a few database statements. The compaction itself runs outside the gate.

**F07: late roots.**
- A run registers with the coordinator before the mark phase reads the release list
  (`ChunkStoreGcService.cs:228`).
- Finalize registers every object its release names before it lifts any quarantine: the release
  definition and file definitions at `IngestSessionEndpoints.cs:770-772`, the chunks at `:856`.
  The registration is held until the release is committed.
- Registrations of finalizes already in flight when a run starts are copied into it. A finalize
  that completed earlier has committed its release, which the mark phase then reads.
- The sweep excludes registered objects inside its exclusive section. Two orders are possible,
  and both are safe:
  - the finalize registered first, so its objects are never quarantined;
  - the sweep quarantined first, so the finalize's resurrection, which follows its
    registration, lifts the quarantine.
- Reclaim lifts, instead of acting on, any tombstone whose object is marked by the current run or
  registered (`ChunkStoreGcService.cs:884`). It restores the row the way a finalize does. This also
  repairs tombstones the old F07 race may have left on referenced objects.

**F08: the watermark is a per-pack snapshot** (`GcTypes.cs:43-76`,
`IndexedPackFileHandler.SnapshotWatermarkAsync`).
- It records every live pack and its length. An entry is a candidate only if its pack is in the
  snapshot and the entry lies below that length.
- Pack numbering (lowest-free) and the on-disk format are unchanged. Pack numbers in the snapshot
  cannot be reused while the run sweeps: only a purge frees a number, purge runs after the sweep,
  and runs never overlap on a store.
- A pending torn-tail cut is taken into account, so an append after the cut never counts as
  before the snapshot.
- E10 and E10b are now regression tests and pass.

**F09: reclaim reservations** (`IChunkStoreGarbageCollector.ReserveForReclaimAsync`,
`IndexedPackFileHandler.CondemnForReclaimAsync`, `GcDoomedEntries`).
- Inside the exclusive section, reclaim resolves the expired tombstones against the **live index**
  and condemns those entries. The tombstone's recorded location can be stale after an earlier
  compaction plus pack-number reuse, so it is no longer used.
- From then until the compaction ends, a condemned entry is absent for every "already stored?"
  decision:
  - a write stores a fresh copy instead of deduplicating (`IndexedPackFileHandler.WriteIndexedDataAsync`);
  - the index-only check reports the object missing (`IndexedPackFileHandler.cs:2780`);
  - finalize refuses, so the client uploads the object again. For chunks this was already the
    finalize index pass. For file definitions, finalize now runs the same index-only check after
    resurrecting them (`IngestSessionEndpoints.cs:814`, `IChunkStoreService.FindFileDefinitionsNotStoredAsync`). Without it, a
    finalize that never asked `files/missing` could resurrect the row of a condemned definition
    from its tombstone, commit, and lose the definition to the compaction. This is found by
    `GcIngestRaceTests.F09_a_finalize_relying_on_a_file_definition_condemned_…`.
  Reads still serve it.
- Compaction already removes only an index entry that still points at the doomed bytes, so a fresh
  copy survives.
- An upload that deduplicated before the reservation has committed its row by then, because of
  the gate, and the decision sees the row as live.

**F21: settings.**
- `retentionHours` below the floor is refused by the mutation (`ChunkStoreMutationService.cs:354`),
  by instance settings (`InstanceMutationService.cs:236`) and by every run
  (`GarbageCollectionOptions.Validate`, which also covers configuration and the schedule).
- The floor is `ChunkStoreGc:MinimumRetentionWindow`: 24 h by default, may be lowered to 1 h and
  no further. Since correctness no longer depends on retention, the window is the operator's undo
  period:
  - 24 h matches the old default and survives a working day;
  - 1 h still exceeds twice the 30-minute idle expiry of an ingest session.
- A run refused for its settings now fails its job instead of staying Pending. Before, a pending
  job blocked every maintenance job on the store and was re-queued on every restart.
- `BuildOptions` copies every configured setting (`GarbageCollectionOptions.Clone`). The compaction
  byte budget, the free-space reserve, the merge thresholds and sealing now take effect. A test
  fails if a setting is added and not copied.
- `BucketConcurrency` was never used (the sweep is sequential) and has been removed.

**Two sealing defects found by the end-to-end test** (not data loss; they kept garbage forever):
- A sealed append pack came back as the append target whenever the bucket was reopened, for
  example after an LRU eviction. The successor was numbered lowest-free, below the sealed pack,
  and a reopened bucket adopted the highest live pack. Sealed packs now carry a persisted
  `.sealed` marker and are never adopted again; see "The sealed marker" below.
- Purge on a freshly opened handler deleted the empty successor as unreferenced. Purge now
  protects the pack a reopened bucket would adopt (`IndexedPackFileHandler.cs:2697`).
- In both cases the same garbage was sealed and deferred on every run.

### The sealed marker (store-format addition)

This is an addition to the store layout. The `.pack`, `.idx`, `.log`, `.bloom` and `.rdef`
formats are unchanged.

- **File.** `<category><prefix>-<N>.sealed` sits next to `<category><prefix>-<N>.pack`, as the
  `.retired` marker does. Only its presence carries meaning. The content, a UTC ISO-8601
  timestamp, is informational. Constant: `IndexedPackFileHandler.SealedMarkerSuffix`
  (`IndexedPackFileHandler.cs:120`).
- **Meaning.** The pack is never appended to again.
- **When it is written.** It goes through `DurableFile.WriteAsync` (temp file, fsync, atomic
  rename, directory fsync), always under the bucket's write lock, in four cases:
  - at rollover, when a pack is full (`:3082`);
  - when a collection seals the append pack so it can be compacted (`:2239`);
  - before a compaction output is published (`:2467`);
  - when a bucket opens with a full but unsealed pack, as legacy stores have (`:3107`).
- **Append target.** A bucket without an append target in memory adopts the highest-numbered live
  (not retired) pack that has **no** marker (`AdoptableAppendPack`, `:3121`). Because sealed packs
  are never adopted, every new pack — a seal's successor included — takes the lowest free number
  again, as in `a4bd618`.
- **Same rule everywhere.** Load-time tail validation, the watermark, reclaim and purge use the
  same rule. Crash recovery therefore validates the tail of the pack that was really being
  appended to, even when it is not the highest-numbered one.
- **Legacy stores** (no markers). They behave as before: the highest live pack is adopted. If it
  is full at the first append, it is sealed and a new pack is allocated. Markers accumulate as
  packs fill or are sealed. An older server that opens a store with markers ignores them. It then
  behaves as it did before this change, so a downgrade loses nothing; only the seal can be
  undone.
- **Crashes and disagreement** (fail safe; when in doubt a pack is sealed):
  - **Crash before the marker is durable:** only a `.bstmp` temp file is left. The store deletes
    it when it opens, and the pack is unsealed, as if the seal never happened. The next run seals
    it again.
  - **Crash after the marker, before the successor exists:** every live pack is sealed, so the
    next append allocates a new pack. The sealed pack is never touched.
  - **Marker names a missing pack** (a crash between an output's marker and its publication, or a
    pack removed by hand): its number counts as taken in the allocator, so a new append target
    can never be created looking sealed. Purge removes the marker under the write lock
    (`:2703`).
  - Markers are never removed from an existing live pack. A retired pack loses its marker only
    after the pack itself is deleted (`:2761`).
- **Tools.**
  - `BinStash.StoreMigration` deletes a pack's marker together with the pack.
  - Backup and restore copy the whole store tree, so markers are included (see
    backup-and-restore.md).
  - Dry runs write nothing.
- **Tests** (`ObjectStoreGarbageCollectorTests`):
  - `Packs_that_stop_being_the_append_target_are_marked_sealed_…`
  - `A_seal_survives_the_bucket_being_reopened_and_purged` (the successor takes the lowest free
    number)
  - `A_store_without_markers_opens_and_works_…`
  - `A_crash_between_the_marker_and_the_successor_…`
  - `A_crash_before_the_marker_was_durable_…`
  - `A_stale_marker_keeps_its_number_taken_until_the_purge_removes_it`
  - `Pack_numbers_are_reused_…`, now run with sealing **on**: 0 failures in 25 runs.

**Dry run** now also reports what the reclaim phase would drop (`reclaimedObjects` /
`reclaimedBytes`, with `gcDryRun` set). Its quarantine count no longer counts objects an earlier
run already quarantined. No GraphQL schema change.

**Scheduler (verified, unchanged).**
- Runs are queued through `ChunkStoreJobGate`. While another GC, rebuild, verify or upgrade job is
  pending or running for the store, the scheduler skips that store and logs `Skipping scheduled
  garbage collection … retrying on a later tick`.
- A single serial worker executes GC jobs, and `GcIngestCoordinator.StartRunAsync` refuses a
  second active run on a store.
- Covered by `ChunkStoreJobExclusionTests`.

### Tests

New tests:
- `GcIngestRaceTests`. A real store, the real ingest endpoints and the real collector, with
  interleavings driven by phase hooks and barriers, never sleeps:
  - F07, finalized after the release list was read, during the sweep, and in flight at run start;
  - F07, deduplicating publish during the run;
  - F09, re-upload during compaction;
  - F09, the decision waits for an upload whose row is not committed yet, over REST and over gRPC;
  - F09, a finalize relying on a condemned file definition is refused (409) and a republish works;
  - a legacy tombstone on a referenced object is lifted;
  - a rowless referenced object is kept;
  - retention floor, every setting reaches the run, dry run;
  - end to end: three releases, abandoned sessions, publishes during mark, sweep and reclaim, runs
    until settled, every release byte-identical, orphans reclaimed, verify clean.
- `GcIngestCoordinatorTests`: the gate, cancellation and late roots.
- `ObjectStoreGarbageCollectorTests`: E10, E10b, a pack created after the snapshot, condemned
  entries, reservations, and the seal surviving a reopen and a purge.
- `ChunkStoreJobExclusionTests`: retention floor at the mutation and in validation.

Each fix was checked by disabling it, and its tests then failed:
- late roots: three F07 tests;
- condemned entries: three tests;
- the REST batch and gRPC batch gates: the commit-ordering test for that transport;
- the finalize file-definition check: the condemned-definition test;
- the seal number and purge fixes: the seal and end-to-end tests.

`IngestContentValidationTests.Grpc_bad_chunk_after_the_first_flush_…` now asserts per-batch row
commits.

Results:
- Release build `--no-incremental`: 0 warnings, 0 errors. StoreMigration builds.
- Core: 411 passed. Serializers: 46 passed. Cli: 88 passed.
- Server, run twice: 677 tests each, 0 failed.
  - Run 1 skipped 4: the three PostgreSQL tests and the opt-in measurement.
  - Run 2 ran against PostgreSQL 17 (`BINSTASH_TEST_POSTGRES`) and skipped only the measurement.
    The PostgreSQL row-conflict tests, gRPC included, pass with per-batch commits.

### Live run (2026-12-12)

Release server in Production over HTTPS (`:5531`), PostgreSQL 17 in Docker, the Release CLI.

The container ran on port 55631, because 55500–55599 is a Windows-excluded port range on this
machine.

For the test, these settings were used:
- `MinimumRetentionWindow` and `RetentionWindow` 1 h (the smallest the product allows);
- drain window 0;
- garbage ratio 0;
- free-space reserve 2 %, because the disk was 92 % full.

Steps:
1. Published 1.0.0–1.0.2 (four shared files, two unique, one carried over). Abandoned two ingest
   sessions holding 40 chunks.
2. **Dry run:** would quarantine 40 objects. **Run 1:** quarantined exactly the 40 orphans.
   - 1.0.3 was finalized and 1.0.4 published entirely **inside** the run (job
     17:21:53.12–17:21:58.33; 1.0.3 finalized 17:21:53.74; 1.0.4 ran 17:21:53.62–17:21:54.91).
   - The run read three releases, so both were protected only by their late-root registration.
3. `retentionHours: 0` and `0.5` were refused: "Quarantine retention must be at least 1 hour …".
4. **Test-only:** the 1 h retention could not elapse in the test, so the tombstones were backdated
   in the disposable database and the abandoned sessions expired.
5. **Run 2,** with 1.0.5 published inside it, sealed the 40 orphan packs (each orphan was alone in
   its bucket's append pack). **Run 3** reclaimed 40 objects, compacted 40 packs, deleted 45 pack
   files (2.9 MB) and left no tombstones.
6. All six releases installed with `binstash release install`, SHA-256 identical, file for file.
   1.0.0 and 1.0.5 again after a server restart.
7. The verify job completed with 0 findings: 298 entries, 6 releases. No orphan has a row left.
   The log has no `INTEGRITY FAILURE` and no error other than the expected missing migration
   history at first start.

### Residual risks

- **Stalls.** Ingest steps wait for a collector decision and vice versa. Each decision is a few
  database statements per bucket that has candidates. Not measured on a large store.
- **Resurrection without reading.** A tombstone lifted because its object is reachable (or by
  finalize) restores the row without reading the bytes, as before. A damaged object regains its
  row until a verify or a failed download removes it again.
- **Misleading log line.** A finalize that relied on an object condemned in the same instant gets
  409 and must publish again. The index-only check logs this as `INTEGRITY FAILURE` (lost by the
  store), although the object was reclaimable garbage being re-referenced. Rare: the session must
  have learned of the object more than a retention window earlier.
- **One process per store.** The single-process assumption (store lock) is what makes an
  in-process gate correct. The design must change before two servers share a store.
- **Unchanged.** F20 (upgrade gating) and F24 (NAS). F18 for new packs.
- **Pack numbers.** Resolved by the sealed marker; pack numbers stay bounded with sealing on, as
  `a4bd618` intended. The marker is a store-layout addition (see "The sealed marker"). An older
  server ignores it, so after a downgrade a seal can be undone and the old perpetual re-seal can
  recur; nothing is lost.
- **Upgrade.** An instance that stored a retention below 24 h, or a configuration that sets one,
  makes every run fail with a clear message until the retention is raised or
  `MinimumRetentionWindow` is lowered (never below 1 h). The scheduler does not loop on this: it
  waits for its interval.

### Pilot advice on GC

- GC may now be enabled, on a schedule, after the pilot's verify job has run clean once.
- Start with the schedule in **Report only** (dry run) for a week. Then switch to normal runs with
  the default 24 h retention (or more).
- Keep the free-space reserve unless the volume is known to be tight, as it is on the test
  machine.
- Keep running the weekly verify job. Do not take backups while a GC job runs (backups are
  offline anyway).

## Status update — 2026-12-11

This section records where every finding stands after the fixes on branch
`feature/pilot-readiness`. It was written against the code, the commit log
(`git log master..feature/pilot-readiness`) and the tests, not against the plan in §4. The
original audit below is kept as it was written; statements it makes that no longer hold carry a
**Superseded (2026-12-11)** note.

"This change" means the work that closes F13, F14, GC-compaction laundering and the gRPC/REST
catalogue-row conflict. At the time of writing it is uncommitted, on top of `0e16221`.

### Summary

**Superseded (2026-12-12):** F07, F08, F09 and F21 are fixed; see the 2026-12-12 summary above.

| State | Count | Findings |
|---|---|---|
| Fixed | 16 | F01, F02, F03, F04, F06, F10, F11, F12, F13, F14, F15, F16, F17, F22, F26, F27 |
| Partly fixed | 5 | F05, F09, F18, F19, F23 |
| Open | 5 | F07, F08, F20, F21, F24 |
| Not a defect | 1 | F25 (no delete API; unchanged) |

With GC off (the default), on a local disk, with one server per store, no known path remains
that loses or corrupts a stored release **silently**:
- Every way the store can fail to produce an object is detected on read, on upload and by the
  verify job.
- Every such object can be repaired by publishing the same content again.

The open items are the GC races (F07–F09, F21), upgrade gating (F20) and the filesystem
assumptions (F24).

### Finding by finding

Commit subjects are from `feature/pilot-readiness`:

| Commit | Subject |
|---|---|
| `8d328c9` | build: bump .NET packages to 10.0.16 to clear NuGet audit failures |
| `89ea39f` | fix(ingest): stop uploads that report success without storing the data |
| `2205635` | fix(storage): durable, verified release definitions and one process per store |
| `d82262f` | fix(integrity): verify content on every download and upload |
| `edc5d3c` | fix(storage): repair torn index tails, survive bad entries, verify a store |
| `b5e2d25` | fix(integrity): close the gaps left by content verification |
| `0e16221` | fix(storage): durable index writes, exclusive maintenance jobs, no rebuild deadlock |

| ID | State | Fixed by | What holds now / what remains |
|----|-------|----------|-------------------------------|
| F01 | Fixed | `2205635` | `.rdef` goes through `DurableFile`: temp file, fsync, atomic replace, then a directory fsync on Linux. All of it happens before the release row commits. |
| F02 | Fixed | `2205635` | The release upgrade reads the new definition back and compares it before changing the row. It deletes the old one only after the commit, and only when nothing references it. |
| F03 | Fixed | `edc5d3c`, `0e16221` | The index log is parsed up to the first invalid record. It is rewritten durably before the next append, so nothing is appended after a tear. |
| F04 | Fixed | `edc5d3c` | The append-pack tail is validated at open. A torn tail is truncated before the next append. Rebuild skips damaged ranges and resyncs instead of failing the bucket. |
| F05 | Partly fixed | `edc5d3c`, this change | A segment that fails to load is retried and marks the bucket degraded, and a read miss reloads it. A damaged bloom no longer takes its segment down. With this change, a miss while a segment is unloaded raises `IncompleteIndexException`. Downloads do not remove rows on it, the index-only checks do not report the object, and the GC mark phase aborts instead of treating the object as absent. The ingest validator still asks the client to re-send such a chunk; that stores a harmless second copy and keeps publishes unblocked. **Remaining:** segments, blooms and log records still carry no checksum. A flipped hash or offset shows up as a miss or a misdirected read, caught by content verification (F10) and by the verify job, not when the bucket loads. |
| F06 | Fixed | `edc5d3c` | Purge, compaction, seal and pack rewrite are refused for a degraded bucket until a rebuild succeeds. The degraded state survives a restart through a `.degraded` marker. |
| F07 | Fixed (2026-12-12) | GC change | Finalize registers its release's objects with the running collection before lifting any quarantine; the sweep excludes them under the ingest/GC gate; reclaim lifts tombstones of marked or registered objects. See the 2026-12-12 status. |
| F08 | Fixed (2026-12-12) | GC change | The watermark is a snapshot of every pack and its length; no format change. E10/E10b are regression tests. |
| F09 | Fixed (2026-12-12) | GC change, this change | 2026-12-12: reclaim condemns the live index entries inside the gate; a re-upload stores a fresh copy and the index-only check reports the object missing. Before (2026-12-11): the race was unchanged. Its end state is no longer permanent: a catalogue row without bytes is found by the index-only check in `files/missing`, `chunks/missing` and finalize. Before this change it poisoned dedup for every later release. The row is removed and the chunk re-uploaded on the next publish; releases that reference it fail to download until then. |
| F10 | Fixed | `d82262f`, `b5e2d25` | BLAKE3 is checked for every chunk read, file definition read and reassembled file. A failed download aborts instead of completing the archive. The CLI verifies archives and installed files. Diff downloads carry hashes too. |
| F11 | Fixed (detection) | `2205635` | Every `.rdef` read is re-hashed against its content address, with no format change. A damaged definition is refused (500 naming the release). |
| F12 | Fixed | `d82262f`, `b5e2d25`, this change | All upload paths verify chunk hashes. New file definitions are reassembled and hash-checked before anything is stored, and request hashes are parsed strictly. This change: a stored definition that is intact but proven wrong is replaced by the validated upload instead of blocking that file forever. |
| F13 | Fixed | `b5e2d25`, this change | `b5e2d25` triaged lost chunks of **new** definitions. This change adds three checks. `files/missing` reads each catalogued definition and checks its chunks for a catalogue row and an index entry. `chunks/missing` index-checks catalogued chunks. Finalize index-checks every chunk of the release. All three use the index, not pack reads, and objects found lost lose their rows. A download that finds a damaged object removes its row, so the next publish of an **unchanged** file re-uploads it. **Limitation:** damage *inside* an entry is only seen when the entry is read (download, definition validation, verify job). Since B4 (below) the verify job removes the rows of the objects it proves damaged too, so a republish after a verify repairs them. |
| F14 | Fixed | `edc5d3c`, this change | Rebuild survives bad entries (`edc5d3c`). This change: a write of an object whose indexed entry is unusable stores a fresh copy and repoints the index. Unusable covers a pack that is gone or short, a corrupt entry, or another object's bytes. An intact entry is never replaced. |
| F15 | Fixed | `edc5d3c` | Read-only `verifyChunkStore` job. It checks every pack entry's checksum and BLAKE3, and every index entry against its pack. It names the releases affected by each bad object. Degraded buckets show in the health probe. Since B4 it also removes the catalogue rows of objects a re-read proves missing or damaged (the pack store itself is still never modified), and damaged ranges no index entry references are warnings, not failures. |
| F16 | Fixed | `2205635`, `b5e2d25` | `<store>/.binstash.lock` is held exclusively per process; a second server refuses to start. `backup.ps1` and `BinStash.StoreMigration` take the same lock. |
| F17 | Fixed | `0e16221`, this change | Pack rewrite: no re-entrant lock, atomic replace, a validating copy that leaves a damaged pack untouched. GC compaction (`CompactPacksAsync`) had the same `ignoreChecks: true` laundering; this change fixes it the same way. |
| F18 | Partly fixed | `2205635`, `0e16221` | Every rename and truncation goes through `DurableFile`, with a directory fsync on Linux: `.rdef`, log rewrite and truncation, segments, blooms, markers, pack rewrite. **Remaining:** creating a new pack file does not fsync its directory, so on Linux a power loss can lose a freshly created pack. That loss is now detected and repaired by republishing (F13), but it is not prevented. |
| F19 | Partly fixed | `edc5d3c` | Torn records left by ENOSPC are repaired at open. An entry appended but not logged is re-indexed. **Remaining:** ingest still has no free-space guard. |
| F20 | Open | — | `Program.cs:437` still runs `Migrate()` unconditionally, and jobs still auto-resume. `ChunkStoreJobGate` (`0e16221`) makes GC, rebuild, verify and release upgrade mutually exclusive per store, but nothing gates a server upgrade. |
| F21 | Fixed (2026-12-12) | GC change | Retention below `ChunkStoreGc:MinimumRetentionWindow` (24 h, may be lowered to 1 h, no further) is refused by the mutation, instance settings and every run. `BuildOptions` copies every setting; the unused `BucketConcurrency` was removed. |
| F22 | Fixed | `d82262f`, `89ea39f` | Downloads go to `<file>.partial` with Create semantics, are verified, then moved into place. The `-c` component filter is sent. |
| F23 | Partly fixed | `b5e2d25` | StoreMigration takes the store lock. **Remaining:** it is still not in `BinStash.slnx`, so CI neither builds nor tests it. "A V5 package aborts GC" is still unverified. |
| F24 | Open (operational) | — | A NAS or SMB/NFS volume is still unsupported. Mitigations: segment-load retries, the degraded state (`edc5d3c`) and the store lock (`2205635`). Antivirus exclusions are still required. |
| F25 | Not a defect | — | Still no delete API. |
| F26 | Fixed | `89ea39f` | Every archive is stored opaque, byte for byte. Semantic extraction is behind an option, off by default. Finalize refuses artifacts the download could not serve. |
| F27 | Fixed | `8d328c9` | Restores cleanly at the configured NuGet audit level, with nothing suppressed. |

### How this change behaves (F13, F14, GC compaction, row conflicts)

**Repair by re-upload (F14).**
- `IndexedPackFileHandler.WriteIndexedDataAsync` accepts a duplicate only after reading the
  existing entry back and finding it intact: pack present, entry inside it, valid checksum,
  indexed length, content hashing to the key. Otherwise it appends a fresh copy and repoints the
  index.
- An I/O error while reading the existing entry fails the write; it never repoints.
- "Newest entry wins" now holds in every tier:
  - Log replay and the in-memory log.
  - Log over segments.
  - Segments ordered by level, then by sequence, at load and after compaction. Before, they were
    sorted by file name, which put `seg-1NN` ahead of `seg-0NN`, and compaction prepended its
    output.
  - LSM merges.
  - GC snapshots.
  - Rebuild, which skips the damaged copy.
- When the superseded record is in the log, the log is rewritten durably, so a record pointing at
  a vanished pack or past the end of one cannot cut off the repair on the next replay.
- A file definition that is a valid entry but does not reassemble to its file is replaced
  through `ReplaceFileDefinitionAsync`. Only the ingest paths call it, after validating the new
  definition.

**Cost of the read-back.** About 0.5 ms per duplicate 64 KiB chunk (0.46, 0.54, and 1.37 ms
under load). Duplicates reach the store only when the catalogue had no row: a crash between the
two writes, a GC quarantine, two sessions racing on the same chunk, or a repair. They are not
every deduplicated chunk of a release.

**Remembering damage.** A download that finds a chunk or definition missing or damaged removes
its catalogue row (`ReleaseEndpoints.ForgetDamagedObjectAsync`):
- Only definitive damage counts: not indexed, pack gone, checksum or content mismatch. An I/O
  error or an incomplete index does not.
- The row is the persistent memory: no schema change, and it survives restarts.
- The full download no longer needs chunk rows, so if the object turns out to be intact after all
  (the index was rebuilt), the release still downloads.
- The diff download still needs the rows. It reports a row-less chunk as an integrity failure
  until the content is published again.

**Cost of the catalogue checks (F13).**

| Measurement | Result |
|---|---|
| Index-only check, 20 000 chunks across 4 060 buckets (opt-in `RepairByUploadTests.Index_only_lookup_cost_for_a_release_of_twenty_thousand_chunks`) | 1 018 ms cold, 521 ms warm (16-way parallel; sequential was about 5 s). Bucket opens dominate, since the handler cache holds 256 of 4 096 buckets. |
| Live: unchanged republish of 3 000 files / 5 629 chunks (245 MB), `files/missing` check, definitions read 16 at a time (3 runs) | 1.0–2.9 s: definitions 0.56–2.36 s, catalogue 15–62 ms, index 0.42–0.51 s |
| Same, definitions read 4 × cores at a time (capped at 64; 24-core machine; 3 runs, final setting) | 1.3–1.7 s: definitions 0.57–0.83 s, catalogue 117–173 ms, index 0.58–0.71 s |
| Same, finalize index pass | 0.43–0.67 s (first setting), 0.67–1.27 s (second) |
| Same, whole unchanged publish (client hashing included) | 3.5–5.4 s wall (both settings) |
| 132-chunk release, `files/missing` check | 53–146 ms |

In plain terms: on an unchanged republish of a 3 000-file release, the checks add roughly 2–3 s
of server time to a 3.5–5.4 s publish (24 cores, small entries). Raising the definition-read
concurrency narrowed the spread (worst definition read 2.4 s → 0.8 s) but shows no clear gain in
wall time. Whether this overhead is acceptable for larger releases is a decision to make. If it
is not, the finalize pass, which repeats the index check, is the obvious thing to drop.

**GC compaction (F17 remainder).** `CompactPacksAsync` now uses the validating scan:
- Damage under a live index entry leaves the whole source pack untouched (not retired, its doomed
  objects deferred) and is reported in the job warnings.
- Damage nothing points into — typically the copy a repair superseded — is dropped and reported.
  It is never copied.
- A valid entry that cannot be keyed (pre-LSM) also leaves its pack untouched.

**Verify job removes catalogue rows (B4, follow-up).** A live end-to-end run found a gap: after the
verify job reported `CorruptObject chunks/79d … checksum mismatch` (3 releases affected),
republishing the same content uploaded 0 chunks and the install still failed. The publish-time
checks are index-only and cannot see damage inside an entry, and the verify job removed no rows.
Only a failed download, which removed the row, let the next publish repair it.
`ChunkStoreVerifyService` now has a third phase, `Catalogue`:
- Every bad object the scan reports (`CorruptObject`, `MissingObject`, `MisdirectedObject`,
  and chunks a release needs that are not in the index) is read once more through the normal read
  path. Its row is removed (`CatalogueRows.ForgetChunksAsync` / `ForgetFileDefinitionsAsync`)
  only when that read fails with definitive damage (`StoredContentCheck.IsDamage`), the rule a
  failed download uses.
- The row stays when the read succeeds (repaired since the scan), fails with an I/O error, a
  sharing violation or `IncompleteIndexException`, or reports "not in the index" in a bucket whose
  index is degraded or was unreadable during the scan. The job result says so per object
  ("catalogue row kept for …; verify again").
- **Storage that went away is not data loss.** After the confirming read, and before any row is
  removed, `IChunkStoreStorage.WhyBucketUnavailable` checks the store root, the `Chunks`/`FileDefs`
  directory and the bucket directory exist and that the bucket directory is not empty (its index
  lives there). If not — an unmounted NAS, a missing store root, a directory that vanished mid-run
  — the row stays and the result says "N damaged-looking object(s) kept their catalogue rows
  because the storage around them is not available (…). Check the storage". A pack missing while
  its siblings and index are present is an individual loss and does cost the row.
- **Removal limit.** A run that would remove more rows than `ChunkStoreVerify:MaxCatalogueRowsRemovedPerRun`
  (default 1 000; 0 disables removal), or, above `FractionLimitAppliesAbove` (default 50) objects,
  more than `MaxCatalogueRowsRemovedFraction` (default 1 %) of the verified pack entries, removes
  none and fails with "Refusing to remove N catalogue row(s) in one run … Check the storage and run
  verify again". That much damage at once is far more likely to be a storage problem than rot.
- The removal is logged as `INTEGRITY FAILURE in chunk store … removed … catalogue row(s)`. The
  job result starts with what to do: how many rows were removed, that each affected release listed
  below must be republished with the same content, and that verify should then run again. The
  count is also in `verifyProgress.catalogueRowsRemoved`.
- A damaged range no index entry references (`DamagedRange … not referenced by the index`,
  typically the copy a repair superseded) costs no row and is now a `Warning` on a `Completed`
  job. The E2E saw `Failed` after a successful repair with 0 bad objects. This is sound because
  every release is walked: a lost object a release needs is not in the index, so the walk reports it
  missing and the release affected, which still fails the job. On a backend without the release
  walk the range stays a failure. `PendingTailRepair` stays a warning; degraded or unreadable
  buckets and unkeyable entries still fail the job.

Interplay with GC (verified in code; verify, GC and rebuild are mutually exclusive per store
through `ChunkStoreJobGate`):
- Mark walks the release definitions and file definitions in the store. It never consults rows,
  so a row-less chunk a release references is still marked and never swept.
- Sweep candidates come from enumerating the store below the watermark, not from rows. Rows only
  supply a tombstone's recorded lengths; an unreferenced damaged object without a row gets a
  zero-length tombstone (an orphan), which resurrection never turns back into a row. Reclaim then handles it like any other
  tombstoned object after the retention window (compaction never copies a damaged entry, and may
  defer the pack; see GC compaction above). Not exercised by a test.
- Reclaim's "live row" check only protects tombstoned objects; a referenced object is never
  tombstoned, so losing its row exposes it to nothing. Since 2026-12-12 reclaim also lifts the
  tombstone of any object the run marked or a finalize registered, with or without a row
  (`GcIngestRaceTests.A_referenced_object_without_a_catalogue_row_is_never_quarantined_or_reclaimed`).
- A damaged file definition a release references makes the mark phase abort, with or without its
  row, until a republish repairs it (unchanged).
- Caveat: `GcQuarantineService.ResurrectAsync` restores the row of a quarantined object from its
  tombstone (`LogicalLength > 0`) without reading it. A damaged object that was quarantined and is
  then resurrected gets its row back until the next verify or failed download removes it again.
- Caveat: damage under a live index entry keeps its pack out of GC compaction (see above) until a
  republish moves the object to a fresh copy.

**Catalogue-row conflicts (gRPC and REST).** Rows are inserted with `INSERT … ON CONFLICT DO
NOTHING` in the same transaction as the session counters and the GC-quarantine lifts
(`CatalogueRows`). A row another session inserted first no longer throws away the call's other
rows. Verified against PostgreSQL 17: `CatalogueRowConflictTests.Postgres_*`.

### Behaviour worth knowing

- **Damage to the newest entry of a pack is treated as crash damage.** At open, its log record is
  dropped. The read reports the object as not indexed instead of a checksum mismatch, and the
  damaged bytes are cut off before the next append. The verify job still names it. Older entries
  read as `InvalidDataException`.
- **A lost pack leaves the bucket degraded until a rebuild.** The log replay stops at the record
  whose pack is gone. The re-upload repairs the object, but purge and compaction stay refused for
  that bucket until a rebuild.
- **A verify job with only `DamagedRange` warnings is clean.** After a repair, the superseded
  damaged copy stays in its pack until GC compaction rewrites that pack (if GC is ever enabled). It
  is reported as a warning on every verify and needs no action.
- **A removed catalogue row means a publish re-uploads the object.** Until then the diff download
  of an affected release is refused, and the billing footprint snapshot is skipped ("reachable
  chunks have no catalogue row").
- **A bucket with an unloadable segment is invisible to the index-only check.** Its misses are
  not evidence, so `files/missing`, `chunks/missing` and finalize report nothing for that bucket
  until a rebuild clears the degraded state. The read path and the verify job still find real
  damage there.
- **A removed row stays removed until the content is published again.** If it never is, the diff
  download of an affected release stays refused and the tenant's billing snapshot stays skipped.
  The full download is not affected.
- **Replacing a file definition is the one deliberate exception to never replacing an intact
  entry.** `ReplaceFileDefinitionAsync` repoints away from an entry that is valid as bytes. It runs
  only from the ingest paths, after the stored definition failed to reassemble to its file and the
  uploaded one passed. Whether that exception is acceptable is a decision to confirm.
- **Some tests do not run by default.**
  - The PostgreSQL tests need `BINSTASH_TEST_POSTGRES` and are skipped otherwise, in CI too.
  - The 20 000-chunk measurement needs `BINSTASH_MEASURE=1`.

### Verified end to end (2026-12-11)

Server from source over HTTPS, PostgreSQL 17 in Docker, the Release CLI.

Both scenarios were run twice:
- During development, as described below.
- On the final build, from a fresh database and store. The corrupt-chunk republish was 1.0.1 and
  the unchanged republish 1.0.2 there.

The outcomes and log lines were the same, and 1.0.0 still installed SHA-256 identical after a
server restart.

**(a) Corrupt chunk, then republish.**
1. One byte flipped inside a chunk entry (server stopped). The entry was the older of two in
   `chunks1c0-0.pack`, so it stays indexed.
2. `release install 1.0.0` failed: the transfer was aborted. The server logged `INTEGRITY FAILURE
   … Chunk 1c0175… (InvalidDataException: Checksum mismatch)` and removed the chunk's row.
3. `release add` of the same folder as 1.0.3 re-sent one file and one chunk. The server logged
   `repaired by upload — re-indexed 1c0175… to a fresh copy at chunks1c0-0.pack@94856+68951; the
   previous entry chunks1c0-0.pack@0+68951 was unusable (checksum mismatch)`.
4. 1.0.0 then installed SHA-256 identical, before and after a server restart.

The same flow for a damaged *newest* entry (dropped at load) healed the same way, with 1.0.1 and
1.0.2.

**(b) Lost bytes, unchanged republish.**
1. `chunks4c8-0.pack` deleted (server stopped). Its catalogue row and the file definitions stayed.
2. Republishing the unchanged folder as 1.0.4 logged `INTEGRITY FAILURE … 1 chunk(s) listed in the
   catalogue are not in the store, found while checking the file definitions a client was about
   to skip`. The CLI re-sent 1 definition and uploaded 1 chunk.
3. 1.0.4 and 1.0.0 installed SHA-256 identical.

### Pilot verdict (2026-12-11)

**Pilot it with BinStash as the primary download source. Keep SVN as the system of record until
the pilot exit criteria below are met.**

The reasons are no longer known defects. With GC off, every silent-loss path found by the audit
is closed, and damage is detected loudly and repairable by republishing. What is missing is
evidence: no long-running production use, no rehearsed restore on the pilot's Linux host, no
crash-consistency harness (§4.3 #19), and F18's unsynced pack-directory entry on Linux.

**Exit criteria for retiring SVN** for releases published during the pilot:
- The pilot runs at least 4–8 weeks with:
  - every weekly verify job clean;
  - every weekly download-and-compare against SVN identical;
  - no unexplained `INTEGRITY FAILURE` in the server log.
- One backup is restored on the pilot host and compared (docs/backup-and-restore.md).
- The new-pack directory fsync (F18) is fixed.

GC stays off until F07, F08, F09 and F21 are fixed. **Superseded (2026-12-12):** they are; see
the pilot advice on GC in the 2026-12-12 status.

### Updated remediation plan

**Before the pilot.** All eight items of the original §4.1 (#0–#8) are done:

| Item | Fix | Done in |
|---|---|---|
| #0 | Zip archives stored opaque | `89ea39f` |
| #1 | Durable, verified `.rdef` | `2205635` |
| #2 | Torn index-log and pack tails repaired at open | `edc5d3c` |
| #3 | Tolerant rebuild | `edc5d3c` |
| #4 | Content verification on read, download and in the CLI | `d82262f` |
| #5 | Upload verification | `d82262f` |
| #6 | Store lock | `2205635` |
| #7 | Degraded state | `edc5d3c` |
| #8 | Verify job | `edc5d3c` |

The package bump (F27) is `8d328c9`. Recommended before the pilot, though not blocking:
- fsync the directory when a new pack file is created (F18, XS);
- a free-space guard on ingest (F19, S).

**During the pilot.** These operational precautions still apply:
- **SVN remains the system of record** (see the verdict).
- **Storage:** local disk only: NTFS, or ext4/xfs. Never a NAS or SMB/NFS (F24).
- **Antivirus:** exclude the store directory from on-access scanning (F05, F24). A transient lock
  no longer hides objects permanently, but it still degrades a bucket until a rebuild.
- **Power:** a UPS, or a controller cache with a battery (F18).
- **One server per store.** This is now enforced by the store lock.
- **Leave GC off** (the default). If an admin enables it anyway:
  - keep `retentionHours` at 24 or more and never use 0 (F21);
  - run the verify job before the first run;
  - treat F07–F09 as live risks.

  **Superseded (2026-12-12):** F07–F09 and F21 are fixed; follow the pilot advice on GC in the
  2026-12-12 status.
- **Run the verify job** (instance admin, chunk-store page) weekly, and after every unclean
  shutdown or power event. A `Failed` job is an incident: stop ingest, back up, then republish the
  affected releases with the same content and run verify again. The job names the affected releases
  and has already removed the catalogue rows of the damaged objects, so the republish uploads exactly
  those and the store repairs itself. A download of an affected release does the same row removal.
  `DamagedRange` warnings on a `Completed` job need no action.
- **Weekly comparison:** install a sample of releases, including the newest, with
  `binstash release install`. It verifies every file against its hash and exits non-zero on any
  failure: 3 on a content mismatch, and an aborted transfer is non-zero too.
  Also compare them against SVN.
- **Watch the server log** for `INTEGRITY FAILURE` and `repaired by upload`.
- **Back up** with the offline procedure in docs/backup-and-restore.md (stop, `pg_dump`, copy the
  store, start). No live copies.
- **Upgrades:** back up first; migrations still auto-apply (F20). Make sure no GC, rebuild,
  verify or upgrade job is pending.
- **Rebuild after a crash** is no longer needed for crash damage, which is repaired at open. A
  rebuild is still what clears a degraded bucket. It is now safe on legacy stores too (F17).
- **Ingest:** only with the official CLI, and Write only for CI service accounts.

**Later** (before GC is enabled or SVN is retired):

| Original item | Finding | State |
|---|---|---|
| #9 | F07 | Done (2026-12-12) |
| #10 | F08 | Done (2026-12-12) |
| #11 | F09 race | Done (2026-12-12) |
| #13 | F21 | Done (2026-12-12) |
| #15 | F05, F18 | Checksums for segments, blooms and log records: open. Directory fsync: done except for new packs. |
| #17 | F13 reconcile | Partly done. Lost objects found on read, at publish or by the verify job lose their rows; the verify job names affected releases (the "verify findings → drop rows" step is done, B4). A job that walks **all** rows against the store (rows without bytes no release references) is still open. |
| #18 | F20, F23 | Migration gate and StoreMigration in CI: open |
| #19 | regression harness | Crash-consistency harness: open |

#12 (purge refusal, `edc5d3c`), #14 (pack rewrite, `0e16221`) and #16 (repair API, this change)
are done.

---

Audit date: 2026-12-10 · Code base: `master` at `576ec64` · Scope: everything between an ingest
request and the bytes a download returns. That covers the store format, its durability, its index,
GC, the DB-to-store ordering, detection, recovery, upgrade and operations.

This is an audit. No production code was changed. Experiments were run against real on-disk stores
in temp directories, using `ObjectStore` directly
(`docs/data-integrity-experiments/DataIntegrityExperiments.cs`, see [Experiments](#experiments)).
PostgreSQL was not needed, and no server instance was started.

Evidence labels:
- **[EXP]**: experimentally confirmed (test id `E#`).
- **[CODE]**: code-verified by reading the cited lines.
- **[SUSP]**: suspected; plausible from the code but not demonstrated.

Part of the code reading was delegated to two read-only sub-audits (ingest/DB ordering and GC
reachability). Every critical or high row was re-opened and traced by the author. The following
details come from those sub-audits and were **not independently verified**:
- `AddReleaseVariants.Down` behaviour;
- "a V5 package aborts GC";
- chunk-store sharing across tenants via storage-class default mappings
  (`TenantMutationService.cs:125-131`);
- tenant delete returning NOT_IMPLEMENTED;
- instance-Admin authorization on GC, rebuild and upgrade triggers
  (`ChunkStoreMutationService.cs:246-284`, `:327`).

All paths are relative to `src/` unless noted.

---

## 1. Executive summary (pilot decision)

> **Superseded (2026-12-11):** the verdict, the list of reasons and the precautions below
> describe `master` at audit time. Every item in "What makes it unsafe as the sole copy today" has
> since been fixed or reduced to GC-only or operational risk; see the
> [status update](#status-update--2026-12-11) for the current verdict and precautions.

**Verdict: pilot it, but not as the system of record.** BinStash can run alongside SVN, with SVN
staying authoritative for the whole pilot and the precautions below in force. It is not yet safe to
be the only copy of a release.

**What is sound.**
- The pack format checksums every entry (xxHash3 over the compressed bytes). Random bit rot inside a
  pack is detected on read, never served silently (E1, E2).
- Pack appends and index-log appends are fsync'd before ingest acknowledges.
- Pack files are append-only, and compaction is copy-forward.
- The GC mark phase aborts instead of guessing when a release or file definition is unreadable.
- Scheduled GC is off by default.
- There is no API that deletes releases, repositories, tenants or stores. Accidental deletion
  through the product is therefore not a realistic path.

**What makes it unsafe as the sole copy today.**

0. **`.zip` files in a release are not stored faithfully, by design** (F26). The CLI routes every
   `.zip` other than `.jar`/`.apk`/`.nupkg` through semantic extraction:
   - Only members ≤ 16 MiB with non-zero length are stored. Larger members are **silently
     dropped**.
   - The original archive bytes are not kept.
   - No reconstruction code exists anywhere.
   - The download endpoint answers 400 for any release that contains such an artifact.

   For release packages that ship zips this is data loss at ingest, and it applies whatever the
   crash behaviour. **This alone rules out using BinStash as the system of record** until zips are
   stored opaque.
1. **Silent-loss paths exist.** Three were reproduced (E4, E3/E13, E6); the rdef one is
   code-verified.
   - A torn index-log record makes later chunks vanish from the index after a second restart (E4).
   - A torn pack tail makes the bucket impossible to re-index with the shipped tooling. With the log
     also lost, intact bytes become unrecoverable (E3, E13).
   - A single unloadable index segment plus a GC purge permanently deleted live pack files. Only 3 of
     9 chunks survived (E6).
   - `.rdef` release definitions are written without fsync or atomic rename, immediately before the
     DB commit. A power loss right after a release is accepted leaves a committed release with no
     (or a zero-length) definition [CODE].
2. **GC, once enabled, has three independent ways to destroy objects a committed release needs**
   (F07–F09).
   - One was demonstrated as far as exposure (E10b): a single seal and one compaction is enough to
     make writes that happen during a GC run eligible for collection.
   - The headline race (a release committed during the mark phase, whose objects are quarantined and
     later reclaimed) is code-verified but not reproduced end-to-end.
3. **Detection is weak.**
   - No end-to-end content verification exists anywhere on the download path. Neither the server nor
     the CLI checks BLAKE3, and wrong bytes are served without error when an index entry is wrong
     (E7).
   - `.rdef` files carry no checksum: 367 of 402 single-bit flips parsed into a *different* release
     definition without any error (E8).
   - No scrub or verify job exists. The health check only writes a probe file.
   - Because of dedup, one bad chunk silently affects every release that contains it. Nothing in the
     DB maps a chunk to the releases that use it, so finding the affected releases means walking
     every release.
4. **Recovery tooling is partial.** Index rebuild exists, but it fails the whole bucket on one bad or
   torn entry (E3, E11). Re-uploading the same content does not repair a rotted chunk (E11). There
   is no reconcile between the DB catalogue and the store.

**Precautions that make a pilot acceptable** (detail in [§4.2](#42-during-the-pilot-operational-precautions)):
- SVN stays the system of record.
- Do not ingest releases containing `.zip` until fix #0 is in.
- Leave GC **off**. It is off by default, and with no delete API there is almost no garbage to
  collect anyway.
- Run one server instance on a local disk (not SMB/NFS), with antivirus exclusions and a UPS or
  controller cache with battery.
- Ingest only with the official CLI.
- Restrict Write to CI service accounts.
- Do not run the release-upgrade job or a rebuild unattended.
- Run a weekly download-and-compare against SVN as the integrity check.
- Take backups as described in [§6](#6-notes-for-the-backuprestore-procedure).

Also land the small "before the pilot" fixes in [§4.1](#41-before-the-pilot). Most are a few hours
each.

---

## 2. Findings

> **Superseded (2026-12-11):** the table describes `master` at audit time; line numbers refer
> to that revision. The current state of each finding is in the
> [status update](#status-update--2026-12-11).

Severity is rated against "silently losing or corrupting a stored release".

Likelihood is rated for a single-instance pilot on local disk, with occasional crashes and power
events. "GC" means the risk applies only when garbage collection runs, either scheduled or
triggered manually by an admin.

| ID | Area | Finding | Severity | Likelihood | Evidence |
|----|------|---------|----------|------------|----------|
| F26 | Ingest semantics | The CLI registers `ZipFormatHandler` unconditionally (`Cli/Program.cs:55`). Every `.zip` except `.jar`/`.apk`/`.nupkg` is stored as extracted members with `ReconstructionKind.Semantic` (`Core/Ingestion/Formats/Zip/ZipReconstructionPlanner.cs:31-70`). Members that are directories, zero-length or **> 16 MiB** are not selected (`ZipMemberSelectionPolicy.cs`), so their content is never stored. The "recipe" holds entry names only (`ZipRecipeBuilder.cs`). No reconstruction code exists in the repository (grep `RecipePayload`), and the download endpoint rejects any release that contains a reconstructed artifact with HTTP 400 (`Server/Endpoints/ReleaseEndpoints.cs:126-131`). Ingest reports success. | Critical | High if releases contain `.zip` | [CODE] |
| F01 | Durability / DB ordering | `.rdef` is written with plain `File.WriteAllBytesAsync`: no temp file plus rename, no fsync (`Infrastructure/Storage/ObjectStore.cs:433-440`). Finalize writes it at `Server/Endpoints/IngestSessionEndpoints.cs:649` and commits the release row at `:792`. A power loss within the OS write-back window leaves a durable release row pointing at a missing or zero-length rdef. The download fails, and every later GC run aborts store-wide (`Server/Services/Reachability/ReleaseReachabilityWalker.cs:98-102`). | Critical | Low–Medium | [CODE] |
| F02 | Durability / upgrade | The release-upgrade job writes the new rdef (no fsync, `Server/Services/ReleaseUpgrade/ReleaseUpgradeService.cs:254`), commits the DB (`:281`), then deletes the old rdef (`:289`). On power loss, the unlink can be durable while the new file's data is not, losing **both** copies. The job rewrites every old-format release in one go. It is admin-triggered and auto-resumed on restart. | Critical | Low | [CODE] |
| F03 | Durability / index log | Crash or ENOSPC during an index-log append leaves a torn record. On open, the log is parsed up to the tear (`Infrastructure/Storage/Indexing/IndexedPackFileHandler.cs:286-302`). New records are then appended **after** the torn bytes (`:318`, `FileMode.Append`). After the next restart the parse is misaligned: every later entry in that bucket's log disappears, and garbage entries appear (one pointed at a non-existent `-773720.pack`). Nothing detects this. A manual rebuild recovers it (E4). | High | Medium | [EXP] E4 |
| F04 | Durability / pack | Crash, ENOSPC or power-loss zero-fill leaves a torn pack tail, and the next append goes after it (`IndexedPackFileHandler.cs:1579-1599`, `:1691`). Reads keep working through the index. But `RebuildIndexFile` uses a strict sequential scanner with no resync (`:638`, `Packing/PackFileEntry.cs:60-112`), so **the whole bucket can no longer be rebuilt** ("Checksum mismatch" / "Bad magic"). If its index is also lost (F03, F05, F18), the intact bytes cannot be re-indexed by any shipped tool (E13). | High | Medium | [EXP] E3, E13 |
| F05 | Index robustness | A segment that fails to load, for any reason including a transient I/O or sharing error, is skipped by a bare `catch` (`IndexedPackFileHandler.cs:261-264`). A corrupt log returns a partial map silently (`:299-302`). Its objects then read as `KeyNotFound` for as long as that handler instance lives, even after the file is fine again. In E12 they became readable again only after the handler was re-created and reloaded the segment. Whether a transient failure realistically meets a purge on the same handler is [SUSP]. Segments and bloom filters have no checksum. Hash or offset flips give misses or wrong locations. | High | Low–Medium | [EXP] E6, E12 / [CODE] |
| F06 | GC purge | Purge treats "not referenced by the loaded index" as garbage, guarded only by `index.Count > 0 \|\| packNumbers.Length == 0` (`IndexedPackFileHandler.cs:1416`). If one segment failed to load but the log (or another segment) has entries, sealed packs older than the drain window are unlinked (`:1436-1451`). The window is 15 min and keyed on pack mtime, which sealed packs always exceed. E6: purge deleted a live pack, and after rebuild **3 of 9 chunks remained**, permanently. Compaction also deletes "stale" segment files that were not loaded (`:1325-1337`). Purge runs on every full GC run (`Server/Services/ChunkStores/ChunkStoreGcService.cs:795`). | Critical | Low (GC only) | [EXP] E6 (drain 0, tiny packs) |
| F07 | GC vs ingest | A release finalized after the mark phase read the release list (`ChunkStoreGcService.cs:362`), but before the sweep reached its buckets, gets its objects quarantined: tombstone plus catalogue row deleted (`:603-622`). Marking in later runs never lifts a tombstone. Reclaim decides "live" only by catalogue row (`:714-727`), so the next full run (≥ 24 h later) **compacts away objects of a committed release**. Ingest is not blocked while GC runs (`HasActiveMaintenanceJobAsync` is only consulted by GC triggers). | Critical | Medium (GC only) | [CODE] (trace verified, not reproduced) |
| F08 | GC watermark | Pack numbers are allocated lowest-free (`IndexedPackFileHandler.cs:1607-1633`). The watermark is "highest non-retired pack plus length" (`:765-777`), compared by file number (`Core/Storage/Gc/GcTypes.cs:52-53`). After **one seal and one compaction** the append target (pack 1) is below the highest pack (2), so every write made during a run counts as "before the watermark" and becomes a sweep candidate. Alone, finalize-time resurrection mitigates it. Combined with F07, even brand-new uploads are exposed. | High (Critical with F07) | High once GC is used | [EXP] E10, E10b |
| F09 | GC vs re-upload | Reclaim checks catalogue rows (`ChunkStoreGcService.cs:714`), then compacts outside the write lock. A concurrent re-upload of the same chunk dedups against the doomed index entry (`IndexedPackFileHandler.cs:531`, `WasNew=false`) and re-inserts the catalogue row (`IngestSessionEndpoints.cs:385-403`). Phase B then removes the entry because it still points at the dead offset (`IndexedPackFileHandler.cs:1204-1208`). The end state is a catalogue row with no bytes, which poisons dedup for every later release. | Critical | Low (GC only) | [CODE] (trace verified, not reproduced) |
| F10 | Detection | **No end-to-end verification.** Reads check only the xxHash3 of whatever entry the index points at (`PackFileEntry.cs:147-152`). The chunk's BLAKE3 is never compared to the requested hash. A misdirected index entry serves another chunk's bytes **without error** (E7). `ReadReleasePackageAsync` does not check the file against its content-addressed name (E8). Download (`Server/Endpoints/ReleaseEndpoints.cs`) verifies neither chunks nor reassembled files. `TarWriter.WriteFileAsync` writes the claimed length and never checks bytes written (`Core/Compression/TarWriter.cs:41-47`). The CLI ignores the `.hash` sidecars the server emits. | High | Low–Medium | [EXP] E7, E8 / [CODE] |
| F11 | Format / rdef | `.rdef` (format v6, `Core/Serialization/ReleasePackageSerializer.cs:31-32`) has no checksum. E8: of 402 single-bit flips, **367 parsed into a different release definition without error**, 34 threw, and 1 was harmless. Truncation is detected (EndOfStream). Paths, lengths or hashes could silently change. Flipped hashes usually make GC abort store-wide (safe, but it blocks GC). | High | Low | [EXP] E8 |
| F12 | Ingest trust | The single-chunk REST upload `POST …/chunks/{checksum}` never computes BLAKE3, yet inserts a catalogue row under the **claimed** hash (`IngestSessionEndpoints.cs:368-405`). File definitions are accepted as sent: chunk list and `FileLength` are unvalidated (`:241-316`, and the gRPC equivalent), and the first writer wins forever. One bad client poisons dedup for every later release on that chunk store, cross-tenant if stores are shared through storage-class mappings. The official CLI uses gRPC or batch upload, which do verify chunk hashes (`:477-479`, `Server/Grpc/IngestGrpcService.cs:300-302`). | Critical (impact) | Low (needs a buggy or malicious client with Write) | [CODE] |
| F13 | DB/store ordering | The DB catalogue is the sole authority for "already have it" (`IngestSessionEndpoints.cs:348`, `:277`, finalize gate `:675`, `:719`). If the store lost an object the DB still lists (F03–F06, F09, or a DB restored newer than the store), clients skip the upload, finalize succeeds, and the release is unreadable. There is no reconcile or scrub. The reverse case (bytes without a row) self-heals. | High | Medium (after any store-side loss) | [CODE] |
| F14 | Recovery | Re-uploading identical content **does not repair** a rotted chunk: the index hit returns `WasNew=false`, and the read still fails (E11). One bad entry makes `RebuildStorageAsync` fail the entire bucket (E11). There is no way to "replace entry X with these verified bytes". | High | Low | [EXP] E11 |
| F15 | Detection | No scrub or verify job or CLI command walks packs, indexes, rdefs and the catalogue. The health check (`Server/Health/ChunkStoreHealthCheck.cs`, `Server/HostedServices/ChunkStoreProbeService.cs`) only times a probe-file write/read and reports free space. Latent corruption is found only when someone downloads. | Medium | High (that errors go unnoticed) | [CODE] |
| F16 | Concurrency | There is no store-level lock file or advisory lock (grep shows none). A second server instance, a blue/green overlap, or `StoreMigration` against a live store would have GC truncate the other's logs, delete its segments and purge packs it still indexes. On Windows the `FileShare.Read` append streams give partial, accidental protection. | Critical | Low (operational) | [CODE] / [SUSP] for Windows behaviour |
| F17 | Recovery tooling | `RebuildPackFilesAsync` holds `_writeLock` and calls `RebuildIndexFile`, which waits on the same non-reentrant `SemaphoreSlim`. It **deadlocks** (E9), leaving the bucket wedged for all writers. It is reached through `RebuildStorageAsync → RepackFileDefsAsync` only when misrouted legacy FileDefs exist (`ObjectStore.cs:304-331`). It also replaces packs non-atomically (`File.Delete` then `File.Move`, `IndexedPackFileHandler.cs:721-722`) and rewrites with `ignoreChecks: true`, which re-checksums (launders) corrupt entries. On Windows it first fails with a sharing violation if an append stream is open. | Medium | Low (legacy stores only; a fresh pilot store is unaffected) | [EXP] E9 / [CODE] |
| F18 | Durability | No directory fsync anywhere (`Indexing/FileAtomicHelper.cs` fsyncs the file only). Log truncation after a flush or publish (`IndexedPackFileHandler.cs:404`, `:1313`), retired markers (`:1237`) and `.rdef` are not fsync'd. Publication itself is ordered safely: old log entries stay valid, and purge re-checks references. The risk is a power loss that loses a segment rename while its log was already truncated. That presents as F05, and feeds F06. | Medium | Low | [SUSP] |
| F19 | Disk full | Ingest has no free-space guard (only GC compaction has one: `GcCompactionBudget`, 10 % reserve). ENOSPC mid-append produces the torn records of F03 and F04. Also, `_logDict.TryAdd` happens before the log append (`IndexedPackFileHandler.cs:549-550`), so a failed log write leaves the in-memory index claiming an entry that a restart forgets. | Medium | Medium | [CODE] / [SUSP] |
| F20 | Upgrade | EF migrations auto-apply at startup with no gate and no pre-migration backup (`Server/Program.cs:409`). Some downs are lossy or refuse (`AddReleaseVariants.Down` refuses with multi-variant releases). Background jobs (GC, rebuild, release upgrade) auto-resume after restart, including after a server upgrade. | Medium | Medium (at each upgrade) | [CODE] (`Program.cs` verified; migration down per sub-audit) |
| F21 | GC configuration | `retentionHours: 0` is accepted for manual runs (`Server/GraphQL/Features/ChunkStores/ChunkStoreMutationService.cs:333` rejects only negative values). That makes quarantined objects reclaimable in the same run and turns F07 into same-run deletion. `BuildOptions` copies only some configured knobs (`ChunkStoreGcService.cs:279-294`), so `MaxBytesToCompactPerRun`, `CompactionFreeSpaceReserveFraction`, `MergePacks*` and `SealAppendPackForCompaction` always use code defaults. | Medium | Low (admin action) | [CODE] |
| F22 | Client | CLI download uses `File.OpenWrite`, which does not truncate. Re-downloading over a larger file leaves stale trailing bytes (`Cli/Clients/BinStashApiClient.cs:196-220`). The `component` query is built but never sent, so a component download fetches the whole release. | Medium | Medium | [CODE] |
| F23 | Format and tooling | The pack header is v1 with a strict magic and version check, so an unknown version errors instead of being misread (good). rdef readers handle v1–v6. A V5 package aborts GC (sub-audit). `tooling/BinStash.StoreMigration` builds today but is not in `BinStash.slnx`, so CI never builds or tests it. It verifies before it swaps (`Program.cs:331-368`) and is only needed for pre-LSM stores. | Low | – | [CODE] |
| F27 | Build / supply chain | **`master` does not restore from a clean checkout.** `Directory.Build.props` promotes NU1903 to an error, and new high-severity advisories now hit transitive `System.Security.Cryptography.Xml`/`Pkcs` 10.0.12 and `Microsoft.Bcl.Cryptography` 10.0.2. CI and any rebuild of the pilot server are blocked until the packages are bumped, which a separate change is handling. This is a maintenance risk for the pilot, not a data-integrity defect. | Medium (operational) | Certain today | [EXP] (restore failure observed) |
| F24 | Filesystem | The design assumes a local POSIX or NTFS volume: mmap'd index segments, same-volume atomic rename, honest fsync, single writer. On SMB/NFS (a NAS) none of these is guaranteed: mmap coherency, rename and replace semantics, flush pass-through, no lock (F16). On Windows, antivirus or backup agents opening packs or segments cause sharing violations on `File.Move`/`File.Delete` and failed segment loads (F05). | High if put on a NAS | Medium (temptation) | [SUSP] |
| F25 | Deletion | There is no release, variant, repository, tenant or chunk-store delete API (repo delete commented out at `Server/GraphQL/Mutation.cs:43`; tenant delete returns NOT_IMPLEMENTED). Only GC (instance Admin or the scheduler; off by default) and the upgrade job destroy data. There is no soft-delete or undo beyond the GC quarantine window. | Low (positive) | – | [CODE] |

### Blast radius

- **One corrupt chunk.** It affects every release that contains it. With dedup, a file that has not
  changed between releases lives in every release since it last changed. A corrupt chunk of a common
  DLL can make **all** releases of a product unreadable. The download fails with a checksum error
  (good, E1), but only for that file.
- **One unusable bucket index** (log or segment, F03–F05) hides 1/4096 of all chunks (or file
  definitions). A release with *N* unique chunks touches a given bucket with probability
  1 − (1 − 1/4096)^N: about 22 % at N = 1 000, 63 % at N = 4 096, 99 % at N = 20 000. **Practically
  every non-trivial release** is affected by one bad bucket.
- **One corrupt rdef** affects one release variant. But it blocks every GC run of the whole store
  until repaired.
- **Finding affected releases.** The DB has no chunk→release or file→release mapping (`Infrastructure/Data/BinStashDbContext.cs`
  DbSets). The only way is a forward walk over every `ReleaseVariant` → rdef → file definitions →
  chunks. That is exactly what the GC mark phase does (`ReleaseReachabilityWalker`), so a "which
  releases contain X" tool is a small adaptation of existing code. It does not exist today.
  **Superseded (2026-12-11):** the verify job (`edc5d3c`) does this walk and names the releases
  affected by each bad object.

### Answers to the audit questions in brief

> **Superseded (2026-12-11)** in part. Torn tails are now repaired at open (F03, F04). Content is
> verified end to end (F10). A verify job exists (F15). Rebuild survives damage, and re-upload
> repairs a damaged object (F14). The rdef and index writes are durable, directory fsync
> included (F01, F18). See the [status update](#status-update--2026-12-11).

1. **Write durability.** Packs and logs are fsync'd per entry, segments and blooms are fsync'd
   before rename, rdefs are not fsync'd (F01), and directories never are (F18). Behaviour on
   interruption:
   - Mid-write: torn tails are not truncated on open (F03, F04).
   - Mid-rename: atomic on the same volume.
   - Mid-index-flush: safe ordering (segment first, then log truncate).
   - Mid-compaction: safe (temp file, publish, retire; purge re-checks).
   - Mid-seal: safe (only creates an empty pack).

   Startup recovery is limited to: segment load failures are skipped (F05); orphan `.packtmp` files
   and retired packs are cleaned by purge (GC only); orphan rdefs are swept by GC. Nothing cleans up
   leftover `*.tmp` files from `FileAtomicHelper`. There is no automatic index rebuild or tail
   validation.
2. **DB vs store ordering.** Object writes are store first, DB second (good). The release row can
   commit while its rdef is not durable (F01). GC can lose objects of committed releases (F07, F09)
   and of in-flight sessions (F08 + F07). Multi-arch variants are handled correctly: roots are per
   variant (`Server/Services/Reachability/ReleaseRootQueries.cs:42-61`).
3. **Detection.** Pack entries are checksummed (E1, E2). There is no BLAKE3 verification on read or
   download (F10). There is no scrub (F15). Effect of a single bit flip by file type:
   - pack: detected;
   - segment hash or offset: miss or wrong data;
   - segment header: the whole bucket silently skipped;
   - bloom: false misses;
   - log: partial index;
   - rdef: mostly a silently different definition (F11).
4. **Recovery.**
   - Indexes can be rebuilt from packs (`ObjectStore.RebuildStorageAsync`, admin job via
     `RebuildJobChannel`), but not when a pack has a torn or rotted entry (F04, F14).
   - Re-upload does not repair (F14).
   - Catalogue rows missing from the DB self-heal on re-ingest.
   - The DB cannot be reconstructed from the store. rdef section 0x01 carries release id, repo id,
     version and date, but not tenants, users, permissions, variant targets or metrics. No tool
     exists.
   - The store cannot be reconstructed from the DB, which holds no content.
5. **Format and upgrade.** Versioned headers with strict checks. Migrations are auto-applied, and the
   down paths are partial (F20). StoreMigration is outside CI (F23). A server upgrade mid-operation
   resumes jobs on restart, and the release upgrade is crash-unsafe (F02).
6. **Operations.**
   - Disk full: F19; compaction is budgeted.
   - NAS or SMB: unsupported in practice (F24).
   - Antivirus: F24, F05.
   - Multiple instances: unprotected (F16).
   - Deletion and retention: no delete API; GC `retentionHours: 0` (F21).
   - Authorization: GC, rebuild and upgrade are instance-Admin only. Ingest Write on a shared chunk
     store is the main trust boundary (F12).
7. **Backup.** See [§6](#6-notes-for-the-backuprestore-procedure).

---

## 3. Experiments

### Status of each experiment (2026-12-11)

`docs/data-integrity-experiments/DataIntegrityExperiments.cs` is still deliberately not compiled.
Experiments whose asserted (buggy) behaviour no longer holds have been **deleted from it**,
because each is covered by a real regression test in `tests/BinStash.Server.Tests/Storage` that
asserts the fixed behaviour.

The four that remain still pass when the file is copied into the test project (re-run
2026-12-11). **Superseded (2026-12-12):** E10 and E10b were removed (now regression tests); E1
and E2 remain.
- E1 and E2, which record correct behaviour.
- E10 and E10b, which still reproduced F08. **Superseded (2026-12-12):** both were removed from
  the file and are now regression tests.

| Exp | Status | Regression test (class.method) |
|-----|--------|--------------------------------|
| E1 | Kept; holds: detected, never served. The flipped entry is the newest in its pack, so opening the bucket now drops its record (`KeyNotFoundException`) instead of reporting a checksum mismatch; an older entry still reads as `InvalidDataException`. | Also covered by `ChunkStoreRebuildTests.E11_rebuild_skips_a_rotted_entry_keeps_its_siblings_and_lets_a_reupload_repair_it` (rot detected on read) |
| E2 | Kept; holds. Four of the five header flips now surface as `KeyNotFoundException` for the same reason. | — |
| E3 | Superseded, deleted | `ChunkStoreCrashRecoveryTests.E3_torn_pack_tail_is_cut_before_the_next_append_and_the_bucket_stays_rebuildable` |
| E4 | Superseded, deleted | `ChunkStoreCrashRecoveryTests.E4_torn_log_tail_is_cut_before_the_next_append_so_later_entries_survive_restarts` |
| E5 | Superseded, deleted. A lost log no longer hides the append pack's chunks: they are re-indexed when the bucket opens. Sealed packs need a rebuild. | `ChunkStoreCrashRecoveryTests.Valid_entry_appended_but_never_logged_is_reindexed_and_never_truncated`, `ChunkStoreRebuildTests.Rebuild_from_packs_alone_recovers_every_intact_entry_around_garbage_and_a_bad_length` |
| E6, E6b | Superseded, deleted | `ChunkStoreDegradedStateTests.E6_corrupt_segment_degrades_the_bucket_and_purge_and_compaction_are_refused_until_rebuild`, `ChunkStoreDegradedStateTests.E6b_corrupt_only_segment_with_empty_log_deletes_nothing` |
| E7 | Superseded, deleted | `ObjectStoreContentVerificationTests.E7_swapped_index_entries_are_detected_instead_of_serving_the_other_chunk`, `ChunkStoreVerifyTests.E7_misdirected_index_entries_are_reported_with_their_hashes`, `RepairByUploadTests.Reupload_repairs_an_index_entry_that_points_at_another_chunk` |
| E8 | Superseded, deleted | `ReleaseDefinitionIntegrityTests.E8_every_single_bit_flip_in_a_stored_definition_is_refused_on_read` |
| E9 | Superseded, deleted | `PackRewriteTests.E9_pack_rewrite_on_a_freshly_opened_bucket_completes` |
| E10, E10b | Superseded, deleted (2026-12-12) | `ObjectStoreGarbageCollectorTests.E10_a_write_after_the_watermark_is_no_candidate_after_a_low_pack_number_was_reused`, `.E10b_a_write_after_the_watermark_is_no_candidate_after_one_seal_and_one_compaction` |
| E11 | Superseded, deleted | `ChunkStoreRebuildTests.E11_rebuild_skips_a_rotted_entry_keeps_its_siblings_and_lets_a_reupload_repair_it`, `RepairByUploadTests.E11_reupload_of_a_rotted_chunk_stores_a_fresh_copy_that_survives_restart_and_rebuild` |
| E12 | Superseded, deleted | `ChunkStoreDegradedStateTests.E12_segment_unavailable_at_open_is_picked_up_on_a_read_miss_and_keeps_the_bucket_degraded`, `ChunkStoreDegradedStateTests.Transient_sharing_violation_on_a_segment_is_reported_then_healed_by_a_read_miss` |
| E13 | Superseded, deleted | `ChunkStoreCrashRecoveryTests.E13_torn_tail_then_append_then_lost_log_is_fully_recoverable` |

Regression tests added by this change for behaviour no experiment covered:
- `RepairByUploadTests`: repair across log replay, flush, compaction and restart; a pack that
  lost its bytes; a crash in the middle of a repair; index-only lookups.
- `CompactionDamageTests`: no laundering during GC compaction.
- `CatalogueRowConflictTests`: row conflicts, in memory and on PostgreSQL.
- `IngestContentValidationTests`: `Files_missing_*`, `Chunks_missing_*`, and replacing a stored
  definition.
- `ReleaseDownloadVerificationTests.Corrupt_chunk_is_an_integrity_failure_that_drops_its_catalogue_row_so_a_publish_repairs_it`

The original description of the experiments follows. Where it says what the store does, it
describes `master` at audit time.

### Original audit text

All experiments live in `docs/data-integrity-experiments/DataIntegrityExperiments.cs`
(trait `Category=DataIntegrityAudit`). They are scratch tests: each logs its observations and
asserts the behaviour observed on `master`, so a fix will flip the assertion. Last full run: 16
tests (E3 has two cases), 0 failed. The class runs in
about 2 minutes on Windows/NTFS.

The file is kept outside the test project on purpose: it pins today's faulty behaviour, adds
minutes to every run, and E9 wedges a handler. To re-run it, copy it to
`tests/BinStash.Server.Tests/Storage/` and run `BinStash.Server.Tests.exe -class
BinStash.Server.Tests.Storage.DataIntegrityExperiments -showLiveOutput`. As each fix lands, invert
the matching experiment and move it into the test project as a regression test.

| Exp | Damage applied | Observed |
|-----|----------------|----------|
| E1 | Flip 1 bit in a pack entry body | Read throws `InvalidDataException: Checksum mismatch`. **Detected.** |
| E2 | Flip 1 bit in each pack header field | magic → `Bad magic`; version → `Unsupported version`; uncompressed length → `Decompressed length mismatch`; compressed length → `EndOfStream`; checksum → `Checksum mismatch`. **All detected.** |
| E3 | Torn pack tail (half an entry, or 4 KiB of zeros), restart, more appends | All chunks still read OK. `RebuildStorageAsync` → **false** for the bucket ("Checksum mismatch" / "Bad magic"). |
| E4 | Truncate 5 bytes off the index log, restart, write 2 chunks, restart | After restart 1: the torn record's chunk → `KeyNotFound`, new chunks OK. After restart 2: **both new chunks → `KeyNotFound`**, and one misparsed entry points at `chunks…-773720.pack`. A manual rebuild restores all of them. |
| E5 | Delete the index log | All chunks in the log → `KeyNotFound`. A rebuild restores them. |
| E6 | Corrupt the header of the bucket's only segment (log non-empty), then GC purge (drain 0) | Chunks → `KeyNotFound`. Purge **deleted 1 live pack**. After rebuild **3/9 chunks readable: permanent loss.** E6b: the same with an empty log is protected by the guard. |
| E7 | Swap the location fields of two segment records | Both reads return **the other chunk's bytes, no error.** |
| E8 | rdef: flip 1 bit in the stored file; sweep 402 single-bit flips through the parser; truncate | The store returns flipped bytes unverified. Parser: **367 parsed-but-different**, 34 threw, 1 identical. Truncation → `EndOfStream`. |
| E9 | Call `RebuildPackFilesAsync` on a freshly opened bucket | **Never completes (deadlock).** With an append stream open (Windows) it first fails with a sharing violation. |
| E10 | Compact and purge pack 0, roll over onto the freed number 0, take a watermark, write | The chunk written after the watermark **is a sweep candidate.** |
| E10b | One seal plus one compaction (no purge, no rollover) | Packs 0 (retired), 1 (append), 2 (compaction output). Watermark = pack 2, so the write after it **is a candidate.** |
| E11 | Rot one chunk, re-upload identical content, rebuild | Re-upload `WasNew=false`; the read still fails. Rebuild → **false for the whole bucket**; the healthy sibling still reads OK. |
| E12 | Segment briefly unavailable while the bucket index first loads | That bucket's segment chunks stay `KeyNotFound` after the file is back. The purge deleted nothing, and the chunk read OK again after the purge: the handler instance had been re-created and had re-loaded the segment. Why it was re-created was not traced. The purge half of the scenario is **not** reproduced. |
| E13 | Torn pack tail, new append, then the log lost | Rebuild → false. **Both chunks unreadable although their bytes are intact.** |

Caveats:
- E6, E10 and E12 use a 512-byte pack size and a zero drain window to reach multi-pack states
  quickly. Production uses 4 GiB packs and a 15-minute drain window keyed on pack mtime, which old
  sealed packs always exceed.
- E7 is a constructed swap. It demonstrates the absence of end-to-end verification, not the
  probability of a particular bit flip.
- F07 and F09 were **not** reproduced. That would need a server, a PostgreSQL instance and
  controlled interleaving.

**Worth keeping?**
- **Not as-is.** The tests assert buggy behaviour, E9 wedges a handler and leaks a store, and the
  class adds about 2 minutes to the suite.
- **As regression tests after the fixes, yes.** E3, E4, E6, E7, E10b, E11 and E13 should be inverted
  ("rebuild succeeds past a torn tail", "log tail is truncated on open", "purge refuses when a
  segment failed to load", "read verifies BLAKE3", "watermark covers the append pack"). E8 should
  become "rdef read verifies its content hash".
- Builds ran with `--no-restore` (and initially `-p:NuGetAudit=false`) because of the NU1903
  restore failure (F23). No NuGet settings were changed.

---

## 4. Remediation plan

> **Superseded (2026-12-11):** the plan as written at audit time. What has been done, what is
> left, and the precautions that still apply are in the
> [updated remediation plan](#updated-remediation-plan).

Effort: XS < 2 h, S ≈ ½–1 day, M ≈ 2–4 days, L > 1 week.

### 4.1 Before the pilot

These are cheap and close the paths that can lose data with GC switched off.

| # | Fix | Closes | Effort |
|---|-----|--------|--------|
| 0 | Store `.zip` files opaque, byte for byte: make `RequiresBytePerfectOutput` true for `.zip` or unregister `ZipFormatHandler` in the CLI, until a verified byte-perfect reconstruction plus a download path exist. Add a test that ingests a zip with a > 16 MiB member and downloads it identically. | F26 | XS (+ S for the test) |
| 1 | Write `.rdef` via temp file, fsync, rename, then fsync the directory, before the DB commit. Do the same in the release-upgrade job, and verify the new rdef by re-reading and re-hashing before the old one is deleted. | F01, F02 | S |
| 2 | On handler open, validate the index log record by record and **truncate it to the last whole record** before appending. Validate the pack tail too: scan the last pack from the last indexed offset and truncate a torn or zero tail. | F03, F04, F19 | M |
| 3 | Make rebuild tolerant: on a bad entry, resync by scanning for the next `BSPK` magic plus a valid checksum, skip and report the bad range, and never fail the whole bucket. | F04, F14, E13 | M |
| 4 | Verify BLAKE3 of every chunk on read in `ObjectStore.ReadChunkAsync` (or at least in the download path). Verify rdef bytes against their file name on read. Have the CLI verify the `.hash` sidecars (or the server-sent hashes) after download and extraction. Fix `File.OpenWrite` to `File.Create`. | F10, F11 (detection), F22 | S |
| 5 | Verify BLAKE3 in the single-chunk upload, or remove the endpoint. Validate file definitions: all chunks exist, lengths sum to `FileLength`. Ideally spot-check the file hash on first use. | F12 | S |
| 6 | Store lock file (`<store>/.lock`, held exclusively for the process lifetime), and refuse to start if it is taken. | F16 | XS |
| 7 | Make segment load failures loud: log at error level and mark the bucket "degraded" so that purge, compaction and stale-segment deletion are **refused** for it. Retry transient I/O instead of skipping. | F05, F06 | S |
| 8 | Add a minimal `verify` admin job or CLI command. Walk every variant → rdef (hash check) → file definitions → chunks (exists in index, checksum and BLAKE3 OK), report affected releases, and also report catalogue rows without bytes. This is the GC mark walker plus a read. | F13, F15, blast-radius question | M |

Also needed before the pilot, and being handled in a separate change: the package bump that makes
`master` restore again (F23, build).

### 4.2 During the pilot (operational precautions)

- **SVN remains the system of record.** BinStash is a parallel copy until §4.1 and the GC items in
  §4.3 are done and have survived a pilot period.
- **Keep GC off.** `ChunkStoreGc:Schedule:Enabled=false` is the default. An instance admin can switch
  it on from the instance-settings page, which writes `ChunkStoreGc:Schedule:Enabled` through
  `Server/GraphQL/Features/Instance/InstanceMutationService.cs:186`, so restrict instance-Admin.
  Do not trigger runs manually either.
  With no delete API, the only garbage is failed ingest sessions, which is negligible. This removes
  F06–F09 and F21 entirely.
- **Do not run** the release-upgrade job (F02) or `RebuildStorage` on an imported or legacy store
  (F17). If a rebuild is ever needed, run it after a fresh backup.
- **One server instance per store**, never pointed at a NAS or SMB/NFS share. Use local NTFS
  (Windows) or ext4/xfs (Linux), on hardware with a UPS or battery-backed write cache (F16, F24, F01).
- **Antivirus:** exclude the store directory (packs, `.idx`, `.bloom`, `.log`, `.rdef`, `.gc/`) from
  on-access scanning on Windows (F05, F24).
- **Disk space:** alert at 80 % on the store volume, and never let it fill: ENOSPC creates torn
  records (F19).
- **Ingest only with the official CLI.** Give Write only to CI service accounts. Use a dedicated
  chunk store for the employer's tenant, not one shared through storage-class defaults (F12).
- **Do not ingest releases that contain `.zip` files** until fix #0 is in (F26). If they are
  ingested anyway, they cannot be downloaded at all (HTTP 400), so the compare below will flag them.
- **Integrity check:** weekly, and after every crash or power event, download a sample of releases
  including the newest, and compare them byte-for-byte or by hash against SVN. The CLI does not
  verify downloads (F10), so the comparison has to be done outside it. Delete the target file before
  each download (F22). Treat any `KeyNotFound` or `Checksum mismatch` in server logs as an incident,
  and stop ingest until it is investigated.
- **After any unclean shutdown:** take a backup first, then queue the chunk-store **Rebuild** job
  (instance Admin; `Server/Services/ChunkStores/ChunkStoreRebuildService.cs`) and read its
  per-bucket failure list.
  - A failing bucket indicates a torn or rotted pack (F04, F14). It is the only pack-level scrub
    that exists today.
  - Its index is left unchanged on failure.
  - A successful rebuild also repairs a torn log (F03).
  - This is safe on a fresh pilot store. It is not safe on an imported legacy store (F17).
- **Upgrades:** back up the DB and store before every server upgrade (migrations auto-apply, F20).
  Make sure no GC, rebuild or upgrade job is pending, because they auto-resume.

### 4.3 Later (before GC is enabled or SVN is retired)

| # | Fix | Closes | Effort |
|---|-----|--------|--------|
| 9 | Reclaim must skip or delete tombstones for objects in the current run's mark set. Re-read release variants committed after mark start before sweeping, or block finalize during sweep. | F07 | M |
| 10 | Take the watermark from the actual append target and treat every pack created after the snapshot as post-watermark, or go back to monotonic pack numbers. | F08 | S |
| 11 | During compaction, the upload path must treat a tombstoned or doomed index entry as absent, or Phase B must re-check the catalogue and tombstone under the write lock. | F09 | M |
| 12 | Purge: refuse a bucket unless every segment loaded and the index is complete; record a per-bucket manifest of segments to compare against. | F06 | S |
| 13 | Enforce a minimum `retentionHours` (for example 24); apply all configured GC knobs in `BuildOptions`. | F21 | XS |
| 14 | Fix `RebuildPackFilesAsync`: no re-entrant lock, atomic replace, never `ignoreChecks` when rewriting. | F17 | S |
| 15 | Checksums for segments, blooms, log records and rdef (a trailer hash). fsync the directory after renames and log truncation. | F05, F11, F18 | M |
| 16 | "Repair" API: overwrite a corrupt entry with verified bytes (re-upload whose BLAKE3 matches → append a new entry and repoint the index). | F14 | S |
| 17 | DB ↔ store reconcile job: rows without bytes → flag affected releases and drop the rows so the next ingest re-uploads. Plus a "releases containing hash X" query. | F13 | M |
| 18 | Migration gate: require an explicit flag or a backup acknowledgement before `Migrate()` on a non-empty DB. Don't auto-resume destructive jobs across a version change. Add StoreMigration to the solution and CI. | F20, F23 | S |
| 19 | Crash-consistency test harness: kill-at-random-point fuzzing of ingest, compaction and publish against a real filesystem, plus the inverted experiments from §3. | regression | L |

---

## 5. Positive observations

These should be preserved.

- **Pack entries are self-describing and checksummed.** Each has magic, version, both lengths and
  an xxHash3. The store is append-only, and compaction copies forward with retirement markers and a
  reference-checked purge. Crash mid-compaction leaves only orphans.
- **The GC mark phase is fail-safe.** It aborts on any unreadable root or file definition
  (`ReleaseReachabilityWalker.cs:86-158`). Quarantine is reversible, and the default retention is
  24 h.
- **Scheduled GC is off by default** (`Core/Storage/Gc/GarbageCollectionOptions.cs:245`). Purge only
  runs in full (non-dry-run, non-skip-reclaim) runs (`ChunkStoreGcService.cs:199`).
- **Compaction is bounded by free space** (`GcCompactionBudget`).
- **Object writes are store-first, DB-second.** A missing catalogue row self-heals on re-ingest.
- **There is no destructive user-facing delete API.**

---

## 6. Notes for the backup/restore procedure

These are store properties that a backup procedure must respect. The procedure itself is being
written separately.

- **The DB and the store must be captured as a consistent pair, with the store not older than the
  DB.**
  - A DB that is newer than the store lists chunks and file definitions the store lacks. Dedup then
    skips their upload, and new releases are silently unreadable (F13).
  - A store that is newer than the DB is harmless: the extra objects are orphans.
  - Order: snapshot or dump the DB first, then the store. Or take one filesystem snapshot (LVM, ZFS,
    VSS) that includes both.
- **Quiesce first.** Pause ingest, and make sure no GC, rebuild or release-upgrade job is running or
  pending. They auto-resume on restart, and a GC run rewrites indexes and deletes packs.
- **File semantics differ:**
  - `*.pack`: append-only. Sealed packs never change, which makes them incremental-friendly.
    Compaction creates new packs and later deletes retired ones.
  - `*.log`: appended and **truncated in place**, so a live copy can be torn.
  - `*.seg-*.idx`, `*.bloom`: replaced via rename.
  - `*.retired`, `*.sealed`: markers (written atomically; `.sealed` since 2026-12-12).
  - `Releases/**.rdef`: write-once, but deleted by upgrade or GC.
  - A file-by-file copy of a live store is therefore not consistent. Use a snapshot or quiesce.
  - A concrete hazard (it matches a finding of the backup work and is consistent with E11 and
    `IndexedPackFileHandler.cs:531`): a live copy can capture a `.log` record that points past the
    end of the copied `.pack`. After restore that chunk reads as torn, and re-uploading it is
    silently skipped as a dedup hit. Pack and log must come from the same point in time.
    **Superseded (2026-12-11)** in its consequence. Opening the bucket drops a log record that
    points past the pack end (`edc5d3c`). The next publish reports the chunk missing (F13), and a
    re-upload stores it again instead of deduplicating (F14). A live copy is still not a
    supported backup.
- **Indexes are derived data, but only rebuildable if the packs are clean** (F04, F14). Back up the
  index files too; do not rely on a rebuild after restore. **Superseded (2026-12-11):** rebuild
  now indexes every valid entry around damage (`edc5d3c`). Backing up the index files is still
  recommended, because a rebuild of a large store is slow.
- **Can be excluded:** `.gc/` (scratch for GC mark spills, `ChunkStoreGcService.cs:167`, and for tenant-footprint computation, `TenantFootprintCalculator.cs:96-98`), `*.packtmp`, `*.tmp`.
- **The DB holds things the store cannot regenerate:** tenants, users, permissions, variant targets,
  metrics and GC tombstones. The store holds things the DB cannot regenerate: all content. Both are
  required.
- **After a restore:**
  - Start a single instance (F16).
  - Keep GC off until a verify walk (§4.1 #8, or a scripted download-and-compare) has passed.
    (2026-12-11: the verify job exists; run it after every restore.)
  - Tombstones restored with the DB refer to pack offsets. They must match the restored store, so
    **restore the DB and store from the same backup set**. **Superseded (2026-12-12)** in part:
    reclaim now resolves locations from the live index and ignores the recorded offsets.
    Restoring both from the same set is still required for the reasons above.
- **Restore test:** periodically restore into a scratch environment and download-compare a sample
  of releases against SVN. That is currently the only end-to-end integrity check available (F10,
  F15). **Superseded (2026-12-11)** in part: downloads, installs and the verify job now check
  content end to end. The periodic restore-and-compare is still the only check that the
  *backup* works.
