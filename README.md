# BinStash: Smart Storage for Your Builds. Chunked, Deduplicated, Compressed.

![License: AGPLv3](https://img.shields.io/badge/license-AGPLv3-blue.svg)
![.NET](https://img.shields.io/badge/.NET-10.0-blueviolet)
![Status](https://img.shields.io/badge/status-alpha-orange)

BinStash is a modern tool for efficiently storing build artifacts and release packages. It uses content-defined chunking, deduplication, and a custom binary format to dramatically reduce redundant storage, especially in CI/CD pipelines.

---

## 🚀 Quickstart

You need a running server: PostgreSQL for metadata plus a local folder on the server for chunk
storage. To try BinStash on your machine, [`tooling/dev-instance/`](tooling/dev-instance/README.md)
starts both (see [Local development](#-local-development)).

1. **Finish first-run setup.** On first start the server prints a `SETUP CODE` to its log. Open
   the server in a browser and complete the setup wizard with it. The wizard creates your tenant,
   the first chunk store, a `standard` storage class mapped to that store, and the admin account.
   The web UI is served only after the frontend has been built (`pnpm build` in
   `src/BinStash.Frontend`); for the local dev instance, `tooling/dev-instance/setup.ps1` runs the
   same setup through the API instead.
2. **Use the CLI.** Every command that talks to the server takes `--url`; commands that work
   inside a tenant also take `--tenant <tenant-slug>`.

```bash
# Log in. Prompts for email and password, then stores a refreshable token for this server.
# For CI, pass --api-key <id>.<secret> (or --token <jwt>) to each command instead.
BinStash.Cli auth login --url https://binstash.example.com

# Create a repository. Releases are stored through a storage class from the setup wizard.
BinStash.Cli repo add --name my-repo --storage-class standard \
  --tenant my-tenant --url https://binstash.example.com

# Add a release. Each top-level folder in ./build_output becomes a component; files placed
# directly in ./build_output go to the component named "default" and are restored at the root.
# A top-level folder that is itself named "default" shares that component (each file keeps its
# own path). With --component-map only the mapped folders are uploaded.
# Every file, archives included, is stored byte for byte; if any file could not be, the upload
# stops with an error and nothing is published.
BinStash.Cli release add -v 1.0.0 -r my-repo -f ./build_output \
  --tenant my-tenant --url https://binstash.example.com

# Restore the release somewhere else (downloads and extracts it).
BinStash.Cli release install -v 1.0.0 -r my-repo -f ./restored \
  --tenant my-tenant --url https://binstash.example.com
```

Instance admins can add further chunk stores. `--local-path` is a folder on the **server** and
must lie inside its `Storage:AllowedRootPath`. A new store is only used once a storage class is
mapped to it. Neither the CLI nor the web UI can do that yet; use the
`setStorageClassDefaultMappings` GraphQL mutation.

```bash
BinStash.Cli chunk-store add --name archive --type Local \
  --local-path /srv/binstash/archive --url https://binstash.example.com
```

Run `BinStash.Cli <command> --help` for every option.

---

## ✨ Features

- 🧩 **FastCDC Chunking** — Configurable, content-defined chunking for optimized diffs.
- 💾 **Deduplication** — Chunk-based deduplication across all releases in the same store.
- 📦 **Custom Binary Format** — Delta-encoded, varint-packed, transpose-compressed metadata.
- 🪶 **Zstd Compression** — Transparent compression for both chunk data and metadata.
- 🔁 **Partial/Delta Downloads** — Download full releases, components, or deltas.
- 🧠 **Pack-Based Chunk Storage** — Efficient on-disk structure with indexed `.pack` files.
- 🧹 **Online Garbage Collection** — Reclaims unreferenced content while the store stays readable and writable.

---

## ⚙️ Build & Install

- **Language**: [.NET 10](https://dotnet.microsoft.com/)
- **Dependencies**:
    - [CliFx](https://github.com/Tyrrrz/CliFx)
    - [Spectre.Console](https://spectreconsole.net/)
    - Custom fork of [ZstdNet](https://github.com/TheBinaryLoop/ZstdNetNGX)

Build with:

```bash
dotnet build --configuration Release
```

Outside `Development` the server needs these settings (in `appsettings.Production.json` or as
environment variables, e.g. `Auth__Jwt__Key`); it refuses to start without the key and the storage root:

| Setting | Required | Meaning |
|---|---|---|
| `ConnectionStrings:BinStashDb` | yes | PostgreSQL connection string. |
| `Auth:Jwt:Key` | yes | Signing key for access tokens: long and random. Keep it stable — changing it invalidates every access token issued with the old one — and back it up. |
| `Auth:Jwt:Issuer` | no | Issuer (`iss`) of the access tokens, checked on every request; defaults to `binstash`. Set a distinct value per deployment if several could ever share a key. |
| `Storage:AllowedRootPath` | yes | Absolute directory that every local chunk store must lie inside. |

---

## 🧰 Local development

Spin up a throwaway local instance — disposable PostgreSQL in Docker plus the server
running from source — with the harness under
[`tooling/dev-instance/`](tooling/dev-instance/README.md):

```pwsh
pwsh tooling/dev-instance/up.ps1      # terminal A: Postgres + server on https://localhost:7117
pwsh tooling/dev-instance/setup.ps1   # terminal B: one-time first-run setup wizard
```

See [`tooling/dev-instance/README.md`](tooling/dev-instance/README.md) for the full flow,
CLI examples, and cleanup.

---

## 🧪 CLI Overview

```bash
BinStash.Cli [options]
BinStash.Cli [command] [...]
```

- `auth`: Log in to and out of BinStash servers
- `chunk-store`: Add/list/show/delete chunk stores
- `repo`: Create/list repositories for organizing releases
- `release`: Add, list, download, install, and delete deduplicated releases
- `analyze`: Estimate what an upload would cost; `analyze chunker` recommends chunk sizes

Run `BinStash.Cli --help`, or `BinStash.Cli <command> --help`, for every command and option.

---

## 🧱 Storage Internals

### 📂 Chunk Storage

- Chunks are stored in `.pack` files grouped by BLAKE3 prefix
- Each `.pack` entry includes:
    - Magic header (`BSPK`)
    - Compressed + uncompressed length
    - xxHash3 checksum
- An `.idx` file tracks chunk offset and length for fast reads
- Files rotate at 4 GiB for performance and portability

### 📂 File Definition Storage

A file definition records how to rebuild one file from its chunks. There is one per distinct file
content, shared by every release that contains that file.

- Each definition is a `BSFD` record: format version, the file's BLAKE3 hash, its length, the
  chunk count, and the ordered chunk hashes (transpose-compressed)
- Definitions are keyed by the file's BLAKE3 hash, so identical files across releases share one
- They live in their own `.pack` files under `FileDefs/`, grouped by hash prefix, and use the same
  Zstd-compressed, xxHash3-checksummed `BSPK` pack entries and index as chunks

### 🧬 Release Format

`.rdef` files include:
- Transpose-compressed file hash table
- Tokenized component + file name strings
- Zstd compression on all sections

The format is implemented in
[`ReleasePackageSerializer.cs`](src/BinStash.Core/Serialization/ReleasePackageSerializer.cs).

---

## 🧹 Garbage Collection

Not every byte a chunk store holds is still referenced. An upload that never finished leaves
orphaned chunks behind, and deleting a release leaves whatever it was the last reference to.
Garbage collection finds that content and gives the space back.

Collection runs **online**: the store is never taken offline, and uploads and downloads continue
against it throughout. It works in four phases — snapshot, mark, sweep, reclaim — and separates
*finding* unreachable content from *destroying* it:

| Phase | What it does |
|-------|--------------|
| Snapshot | Records each bucket's append position, so content written after the run started is never a candidate. |
| Mark | Walks every release to the chunks and file definitions it reaches. |
| Sweep | Quarantines everything the mark phase did not reach. **Reversible** — the bytes are still on disk. |
| Reclaim | Physically drops content whose quarantine has expired. The only irreversible step. |

Quarantine is what makes this safe to run against live traffic. A quarantined object stops being
deduplicated against, so new uploads simply re-upload it; an upload already in flight that was
told "this already exists" recovers its reference when it finishes. Nothing is destroyed until the
retention window has passed **and** no ingest session older than the quarantine is still running.

### Running it

From **Instance → Chunk stores → *store* → Collect garbage**, or via GraphQL:

```graphql
mutation {
  collectChunkStoreGarbage(chunkStoreId: "…", dryRun: true) {
    id
    status
  }
}
```

Two non-destructive modes are available for getting comfortable with what a run would do:

- **Report only** (`dryRun`) — measures what would be collected and changes nothing.
- **Quarantine only** (`skipReclaim`) — hides unreachable content but destroys nothing, leaving
  reclamation as a separate, deliberate step.

### Running it on a schedule

Unattended collection is configured under **Instance → Settings → Collection**, and is **disabled
by default**: collection destroys unreachable content once its quarantine expires, so an instance
has to opt in rather than inherit it from an upgrade.

| Setting | Meaning |
|---------|---------|
| Collect every | How long since the last run before a store is collected again. |
| Keep recoverable for | Quarantine retention: how long collected content stays recoverable. At least `ChunkStoreGc:MinimumRetentionWindow` (24 h by default; may be lowered to 1 h, never further). Manual runs refuse a shorter per-run override too. |
| Only start during set hours | Optional UTC window for *starting* a run. A run in progress is never interrupted. |
| Report only / Quarantine only | Apply the non-destructive modes above to scheduled runs. |

The settings are stored per instance and take effect without a restart. They can also be supplied
through the `ChunkStoreGc` configuration section — as `appsettings.json` or environment variables —
which takes precedence over the UI, so a deployment can pin a value operators must not change:

```jsonc
{
  "ChunkStoreGc": {
    "RetentionWindow": "24:00:00",
    "Schedule": {
      "Enabled": true,
      "Interval": "24:00:00",
      "WindowStartHourUtc": 22,
      "WindowEndHourUtc": 4
    }
  }
}
```

Progress and results are reported per run on the chunk store's page. Quarantined, dropped and
freed-on-disk are tracked separately on purpose: compaction rewrites a pack file's survivors into a
new file, so the volume only shrinks once the superseded file is unlinked, which is usually a later
run's doing.

---

## 📚 Documentation

- [Local development instance](tooling/dev-instance/README.md)
- CLI reference: `BinStash.Cli --help` and `BinStash.Cli <command> --help`

---

## 📜 License

BinStash is Copyright © 2025 Lukas Eßmann.

BinStash is dual-licensed:
- For open-source use, it's licensed under the terms of the [GNU Affero General Public License v3.0](https://www.gnu.org/licenses/agpl-3.0.html).
- For commercial or SaaS use without AGPLv3 obligations, a commercial license is available. See [LICENSE-COMMERCIAL.md](LICENSE-COMMERCIAL.md) or contact contact-binstash@allanonmail.com for details.

---

> BinStash is for developers, CI/CD users, and artifact-heavy systems that value immutability, reproducibility, and efficient storage.