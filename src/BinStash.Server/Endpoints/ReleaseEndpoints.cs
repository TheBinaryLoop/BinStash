// Copyright (C) 2025-2026  Lukas Eßmann
// 
//     This program is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published
//     by the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
// 
//     This program is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
// 
//     You should have received a copy of the GNU Affero General Public License
//     along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BinStash.Contracts.Hashing;
using BinStash.Contracts.Release;
using BinStash.Contracts.Repo;
using BinStash.Core.Auth.Repository;
using BinStash.Core.Billing;
using BinStash.Core.Compression;
using BinStash.Core.Entities;
using BinStash.Core.Serialization;
using BinStash.Core.Storage;
using BinStash.Infrastructure.Data;
using BinStash.Infrastructure.Storage.FileDefinition;
using BinStash.Server.Extensions;
using BinStash.Server.Helpers;
using BinStash.Server.Middlewares;
using BinStash.Server.Services.ChunkStores;
using BinStash.Server.Services.Ingest;
using BinStash.Server.Services.Releases;
using BinStash.Core.Traffic;
using BinStash.Server.Services.Usage;
using BinStash.Server.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ZstdNet;
using KeyNotFoundException = System.Collections.Generic.KeyNotFoundException;

using BinStash.Core.Auditing;

namespace BinStash.Server.Endpoints;

public static class ReleaseEndpoints
{
    // BILLING: Metered endpoints: release download. NOT metered: health, OpenAPI, GraphQL.

    public static RouteGroupBuilder MapReleaseEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/tenants/{tenantId:guid}/repositories/{repoId:guid}/releases")
            .WithTags("Releases")
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .RequireAuthorization();
        
        // Release reads (get by id, list) and custom properties are served by GraphQL
        // (query { release(id) { customProperties } }, query { repository { releases } }).
        // REST is kept only for the binary release-package download, which GraphQL cannot serve.

        group.MapGet("/{id:guid}/download", GetReleaseDownloadAsync)
            .WithDescription("Download a release package.")
            .WithSummary("Download Release")
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status400BadRequest)
            .RequireRepoPermission(RepositoryPermission.Read);

        group.MapGet("/{id:guid}/download/{downloadId:guid}/failure", GetReleaseDownloadFailure)
            .WithDescription("Why a download of this release was aborted after it had started streaming: the " +
                             "integrity problem a refusal before streaming would have returned, or 404 if the " +
                             "download (named by its " + ReleaseDownloadFailures.DownloadIdHeader + " response " +
                             "header) was not aborted by an integrity failure, or that is no longer known.")
            .WithSummary("Download Failure")
            .ProducesProblem(StatusCodes.Status500InternalServerError)
            .Produces(StatusCodes.Status404NotFound)
            .RequireRepoPermission(RepositoryPermission.Read);

        return group;
    }

    /// <summary>See <see cref="ReleaseDownloadFailures"/>.</summary>
    /// <remarks>Bound like the download itself: the release must belong to the authorised repository in the route tenant.</remarks>
    private static async Task<IResult> GetReleaseDownloadFailure(Guid tenantId, Guid repoId, Guid id, Guid downloadId, BinStashDbContext db, ReleaseDownloadFailures failures, CancellationToken ct)
    {
        var releaseInRepo = await db.Releases.AsNoTracking()
            .AnyAsync(r => r.Id == id && r.RepoId == repoId && r.Repository.TenantId == tenantId, ct);
        if (!releaseInRepo)
            return Results.NotFound();

        return failures.Find(downloadId, tenantId, id) is { } failure
            ? IntegrityProblem(failure)
            : Results.NotFound();
    }

    private static async Task<IResult> GetReleaseDownloadAsync(Guid tenantId, Guid repoId, Guid id, string? component, string? file, string? target, Guid? diffReleaseId, HttpResponse response, BinStashDbContext db, IChunkStoreService chunkStoreService, IUsageMeteringService meteringService, ITrafficRecorder trafficRecorder, TenantQuotaGuard quota, IOptions<BillingSettings> billingOptions, IAuditLogWriter audit, ReleaseDownloadFailures downloadFailures, ILoggerFactory loggerFactory, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(file) && string.IsNullOrEmpty(component))
            return Results.BadRequest("Component must be specified when requesting a specific file.");

        // Checked before any work: this is the endpoint the egress meter bills against, so a
        // tenant that is out of plan must be turned away before it is served a single byte.
        var egressAdmission = await quota.CheckEgressAsync(tenantId, ct);
        if (!egressAdmission.IsAllowed)
            return egressAdmission.ToProblem();

        // The route filter authorized the caller for {repoId} in the request's tenant, and nothing
        // else. Every object served is therefore bound to that repository, and the repository to
        // the route's tenant, which is also the tenant metered and audited below. A release that
        // exists elsewhere is answered exactly like one that does not exist at all, so the
        // response does not confirm that an id is valid somewhere.
        var repo = await db.Repositories
            .Include(r => r.ChunkStore)
            .FirstOrDefaultAsync(r => r.Id == repoId && r.TenantId == tenantId, ct);

        if (repo == null)
            return Results.NotFound();

        var release = await db.Releases.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id && r.RepoId == repo.Id, ct);
        if (release == null)
            return Results.NotFound();

        if (diffReleaseId is not null && diffReleaseId == release.Id)
            return Results.BadRequest("Cannot create a diff release against itself.");

        Release? diffRelease = null;
        if (diffReleaseId is not null)
        {
            diffRelease = await db.Releases.AsNoTracking().FirstOrDefaultAsync(r => r.Id == diffReleaseId && r.RepoId == repo.Id, ct);
            if (diffRelease is null)
                return Results.NotFound("Diff release not found.");
        }

        var variantResult = await ResolveVariantAsync(db, release.Id, target);
        if (variantResult.Error is not null)
            return variantResult.Error;

        var variant = variantResult.Variant!;

        var packageData = await ReadReleaseDefinitionAsync(chunkStoreService, repo.ChunkStore, variant.ReleaseDefinitionChecksum, release.Id);

        var (releasePackage, _) = await ReleasePackageSerializer.DeserializeAsync(packageData);

        var artifacts = ResolveDownloadArtifacts(releasePackage, component, file).ToList();
        if (artifacts.Count == 0)
        {
            if (!string.IsNullOrEmpty(file) && !string.IsNullOrEmpty(component))
                return Results.NotFound($"File '{file}' not found in component '{component}'.");
            return Results.NotFound("No files found for the requested component.");
        }

        var unsupportedArtifacts = artifacts
            .Where(x => x.Artifact.Backing is not OpaqueBlobBacking)
            .ToList();

        if (unsupportedArtifacts.Count > 0)
        {
            return Results.BadRequest("This download endpoint currently only supports opaque-backed artifacts. " +
                                      $"Unsupported artifacts: {string.Join(", ", unsupportedArtifacts.Select(x => x.Artifact.Path))}");
        }

        var logger = loggerFactory.CreateLogger("BinStash.Server.Endpoints.ReleaseEndpoints");
        var sw = Stopwatch.StartNew();

        var opaqueArtifacts = artifacts
            .Select(x => (x.ComponentName, x.RelativePath, x.Artifact, Backing: (OpaqueBlobBacking)x.Artifact.Backing))
            .ToList();

        var contentHashes = opaqueArtifacts
            .Where(x => x.Backing.ContentHash != null)
            .Select(x => x.Backing.ContentHash!.Value)
            .Distinct()
            .ToList();

        sw.Restart();

        var fileChunkMap = new ConcurrentDictionary<Hash32, List<(Hash32 Hash, int Length)>>();
        var storageKeyToFileHash = new ConcurrentDictionary<Hash32, Hash32>();
        var fileLengthByKey = new ConcurrentDictionary<Hash32, long>();

        try
        {
            using var throttler = new SemaphoreSlim(32);
            await Task.WhenAll(contentHashes.Select(async contentKey =>
            {
                await throttler.WaitAsync();
                try
                {
                    // Verified by the store: a record that describes another file is rejected.
                    var fileDefinitionBlob = await ReadFileDefinitionAsync(chunkStoreService, repo.ChunkStore, contentKey);

                    var record = FileDefinitionRecord.Deserialize(fileDefinitionBlob);
                    storageKeyToFileHash[contentKey] = record.FileHash;
                    fileLengthByKey[contentKey] = record.FileLength;

                    var chunkList = record.ChunkHashes
                        .Select(static x => (x, -1))
                        .ToList();

                    fileChunkMap[contentKey] = chunkList;
                }
                finally
                {
                    throttler.Release();
                }
            }));

            // The release definition and the file definition were written independently; if they
            // disagree on a file's length, one of them is wrong and the archive cannot be framed.
            // Caught here, before a single byte is sent, rather than half-way through the stream.
            // A recorded length of 0 on a definition that lists chunks means "unknown": that is how
            // BinStash.StoreMigration converts legacy definitions whose catalogue row was missing.
            // Those are still verified in full while streaming (length and content hash).
            foreach (var entry in opaqueArtifacts)
            {
                if (entry.Backing.ContentHash is not { } key || entry.Backing.Length is not { } declared)
                    continue;

                if (fileLengthByKey.TryGetValue(key, out var recorded) && recorded != declared
                    && !IngestContentValidator.IsLegacyUnknownLength(recorded, fileChunkMap[key].Count))
                {
                    throw new ContentIntegrityException(ContentObjectKind.FileDefinition, key, null,
                        $"File definition {key.ToHexString()} records {recorded} bytes but the release " +
                        $"definition declares {declared} bytes for '{entry.Artifact.Path}'.");
                }
            }
        }
        catch (ContentIntegrityException ex)
        {
            LogIntegrityFailure(logger, ex, repo, release, target: null);
            await ForgetDamagedObjectAsync(db, repo, ex, logger);
            return IntegrityProblem(ex);
        }

        var uniqueChunks = fileChunkMap.Values
            .SelectMany(x => x.Select(c => c.Hash))
            .Distinct()
            .ToList();

        var chunkInfos = await db.Chunks.AsNoTracking()
            .Where(c => c.ChunkStoreId == repo.ChunkStoreId && uniqueChunks.Contains(c.Checksum))
            .ToListAsync();

        var chunkInfoMap = chunkInfos.ToDictionary(c => c.Checksum, c => c.Length);

        // A full download needs no chunk lengths from the catalogue (every chunk is read and
        // verified as it is streamed), so a chunk whose row was removed after a failed read is
        // simply read again: if it is intact after all — the earlier failure was an index that
        // has since been rebuilt — the release downloads; if not, the read reports it.
        FillChunkLengths(fileChunkMap.Values, chunkInfoMap, requireAll: false);

        Debug.WriteLine($"[ReleaseDownload] Built file-chunk map with {uniqueChunks.Count} unique chunks (in {sw.ElapsedMilliseconds} ms)");
        sw.Stop();



        response.Headers.ContentEncoding = "identity";
        response.ContentType = "application/zstd";

        var fileName = $"{(component != null ? $"component-{component}-" : "release-")}{release.Id}{(diffRelease != null ? ".diff" : "")}.tar.zst";
        response.Headers.ContentDisposition = new System.Net.Mime.ContentDisposition
        {
            FileName = fileName,
            Inline = false
        }.ToString();

        // Sent with the headers, before the first body byte, so a client whose transfer is cut can
        // still ask why (see ReleaseDownloadFailures).
        var downloadId = Guid.NewGuid();
        response.Headers[ReleaseDownloadFailures.DownloadIdHeader] = downloadId.ToString();

        // BILLING: Metered endpoints: release download. Counts actual bytes written to response
        // stream. NOT metered: health, OpenAPI, GraphQL.
        //
        // Metered in increments rather than once at the end. A download of a large release runs
        // for minutes; if the process dies, the client disconnects, or the stream throws partway
        // through, everything served so far used to be billed as nothing. Now at most one
        // checkpoint's worth is lost.
        var countingBody = new MeteredResponseStream(response.Body, billingOptions.Value.EgressMeterCheckpointBytes, delta => RecordEgressSafely(meteringService, trafficRecorder, logger, tenantId, delta));

        // Between the archive writers and the response. On failure it is switched off before the
        // writers are disposed, so their disposal cannot complete the archive (see the type).
        var gate = new DiscardableWriteStream(countingBody);

        var servedToCompletion = false;
        string? currentEntry = null;
        IResult? earlyResult = null;
        Exception? streamFailure = null;
        try
        {
        await using (var compressor = new CompressionStream(gate))
        await using (var tarWriter = new TarWriter(compressor))
        {
            try
            {
                earlyResult = await WriteArchiveAsync(tarWriter);
            }
            catch (Exception ex)
            {
                streamFailure = ex;
            }

            // Either way, nothing more may reach the client: not the tar trailer, not the zstd
            // epilogue — and for an early result, not the bytes that would start the response
            // before the result gets to set its status code.
            if (streamFailure is not null || earlyResult is not null)
                gate.Discard();
        } // end await using tarWriter + compressor — flushes compressed bytes to countingBody

        if (earlyResult is not null && countingBody.BytesWritten == 0 && !response.HasStarted)
            return earlyResult;

        if (earlyResult is not null)
            streamFailure = new InvalidOperationException("The download could not be completed after streaming had started.");

        if (streamFailure is not null)
            return await HandleStreamFailureAsync(streamFailure);

        servedToCompletion = true;
        }
        finally
        {
            // Whatever has not yet been checkpointed. Runs on the abort path too — a download the
            // client walked away from still consumed the bandwidth it consumed.
            var unmetered = countingBody.TakeUnmeteredBytes();
            if (unmetered > 0)
                RecordEgressSafely(meteringService, trafficRecorder, logger, tenantId, unmetered);

            // Egress is the other half of the artifact store's audit trail: who pulled what.
            // Written next to the meter so it reports the bytes actually served rather than the
            // bytes requested — a cancelled or partial download is recorded as such, and as
            // Failed rather than Success.
            //
            // Nothing was served and nothing completed means the request failed one of the
            // lookups above and never became a download; there is no egress event to record.
            if (servedToCompletion || countingBody.BytesWritten > 0)
            {
                await audit.WriteAsync(new AuditEntryDraft
                {
                    Action = AuditActions.ReleaseDownloaded,
                    TenantId = tenantId,
                    Outcome = servedToCompletion ? AuditOutcome.Success : AuditOutcome.Failed,
                    TargetType = nameof(Release),
                    TargetId = release.Id.ToString(),
                    TargetName = $"{repo.Name} {release.Version}",
                    Metadata = new Dictionary<string, object?>
                    {
                        ["repositoryId"] = repo.Id,
                        ["version"] = release.Version,
                        ["bytesServed"] = countingBody.BytesWritten,
                        ["completed"] = servedToCompletion,
                        ["component"] = component,
                        ["file"] = file,
                        ["diffFromReleaseId"] = diffReleaseId
                    }
                });
            }
        }

        return Results.Empty;

        // Decides how a failure surfaces. Before anything reached the client the status code can
        // still say so; after that it cannot, and the only honest signal left is to abort the
        // connection — a client then sees a failed transfer instead of a short file that ended
        // "successfully".
        async Task<IResult> HandleStreamFailureAsync(Exception ex)
        {
            var nothingSent = countingBody.BytesWritten == 0 && !response.HasStarted;

            if (ex is ContentIntegrityException integrity)
            {
                LogIntegrityFailure(logger, integrity, repo, release, currentEntry);
                await ForgetDamagedObjectAsync(db, repo, integrity, logger);
                if (nothingSent)
                    return IntegrityProblem(integrity);

                // Recorded before the abort: the client asks the moment its transfer breaks off.
                downloadFailures.Record(downloadId, tenantId, release.Id, integrity);
            }
            else if (ex is OperationCanceledException && ct.IsCancellationRequested)
            {
                logger.LogInformation("Download of release {ReleaseId} ({Repository} {Version}) was cancelled by the client after {Bytes} bytes.",
                    release.Id, repo.Name, release.Version, countingBody.BytesWritten);
            }
            else
            {
                if (nothingSent)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw();

                logger.LogError(ex,
                    "Download of release {ReleaseId} ({Repository} {Version}) from chunk store {ChunkStoreName} ({ChunkStoreId}) failed " +
                    "while serving '{Entry}' after {Bytes} bytes; aborting the response.",
                    release.Id, repo.Name, release.Version, repo.ChunkStore.Name, repo.ChunkStoreId, currentEntry, countingBody.BytesWritten);
            }

            response.HttpContext.Abort();
            return Results.Empty;
        }

        // The archive body. Returns a result only for a request that turns out to be invalid
        // before anything has been written; failures part-way through are thrown.
        async Task<IResult?> WriteArchiveAsync(TarWriter tarWriter)
        {
        if (diffRelease is not null)
        {
            // Always the same target on both sides. A linux-to-windows delta is very nearly the
            // whole payload, so producing one would be pure waste dressed up as an optimisation.
            var diffVariant = await db.ReleaseVariants
                .AsNoTracking()
                .FirstOrDefaultAsync(v => v.ReleaseId == diffRelease.Id && v.TargetKey == variant.TargetKey);

            if (diffVariant is null)
            {
                return Results.BadRequest(
                    $"Release '{diffRelease.Version}' has no '{variant.TargetKey}' variant, so it cannot be " +
                    "used as a diff base for this download.");
            }

            var diffPackageData = await ReadReleaseDefinitionAsync(chunkStoreService, repo.ChunkStore, diffVariant.ReleaseDefinitionChecksum, diffRelease.Id);

            var (diffReleasePackage, _) = await ReleasePackageSerializer.DeserializeAsync(diffPackageData);

            var diffArtifacts = ResolveDownloadArtifacts(diffReleasePackage, component, file).ToList();
            if (diffArtifacts.Any(x => x.Artifact.Backing is not OpaqueBlobBacking))
            {
                return Results.BadRequest("Diff download currently only supports opaque-backed artifacts.");
            }

            var diffOpaqueArtifacts = diffArtifacts
                .Select(x => (x.ComponentName, x.RelativePath, x.Artifact, Backing: (OpaqueBlobBacking)x.Artifact.Backing))
                .ToList();

            var diffContentHashes = diffOpaqueArtifacts
                .Where(x => x.Backing.ContentHash != null)
                .Select(x => x.Backing.ContentHash!.Value)
                .Distinct()
                .Except(contentHashes)
                .ToList();

            var diffFileChunkMap = new ConcurrentDictionary<Hash32, List<(Hash32 Hash, int Length)>>();
            var diffStorageKeyToFileHash = new ConcurrentDictionary<Hash32, Hash32>();

            using (var throttler = new SemaphoreSlim(32))
            {
                await Task.WhenAll(diffContentHashes.Select(async contentHash =>
                {
                    await throttler.WaitAsync();
                    try
                    {
                        var fileDefinitionBlob = await ReadFileDefinitionAsync(chunkStoreService, repo.ChunkStore, contentHash);

                        var record = FileDefinitionRecord.Deserialize(fileDefinitionBlob);
                        diffStorageKeyToFileHash[contentHash] = record.FileHash;

                        var chunkList = record.ChunkHashes
                            .Select(static x => (x, -1))
                            .ToList();

                        diffFileChunkMap[contentHash] = chunkList;
                    }
                    finally
                    {
                        throttler.Release();
                    }
                }));
            }

            var diffUniqueChunks = diffFileChunkMap.Values
                .SelectMany(x => x.Select(c => c.Hash))
                .Distinct()
                .Except(uniqueChunks)
                .ToList();

            var diffChunkInfos = await db.Chunks.AsNoTracking()
                .Where(c => c.ChunkStoreId == repo.ChunkStoreId && diffUniqueChunks.Contains(c.Checksum))
                .ToListAsync();

            chunkInfos.AddRange(diffChunkInfos);

            foreach (var chunk in diffChunkInfos)
                chunkInfoMap[chunk.Checksum] = chunk.Length;

            FillChunkLengths(diffFileChunkMap.Values, chunkInfoMap, requireAll: true);

            foreach (var kvp in diffFileChunkMap)
                fileChunkMap.TryAdd(kvp.Key, kvp.Value);

            var currentFiles = ToLegacyDeltaFiles(opaqueArtifacts, storageKeyToFileHash);
            // The base release's files resolve through both maps: diffStorageKeyToFileHash only
            // holds the content the current release does not also have. Resolving through it alone
            // gave every unchanged file a zero hash on the base side, so it looked modified and the
            // chunk-map lookup for that zero hash failed the whole diff download.
            var baseKeyToFileHash = new Dictionary<Hash32, Hash32>(storageKeyToFileHash);
            foreach (var (key, fileHash) in diffStorageKeyToFileHash)
                baseKeyToFileHash[key] = fileHash;
            var baseFiles = ToLegacyDeltaFiles(diffOpaqueArtifacts, baseKeyToFileHash);

            var (deltaManifest, newChunkChecksums, newFileChecksums) = DeltaCalculator.ComputeDeltaManifest(
                baseFiles,
                currentFiles,
                fileChunkMap.ToDictionary(),
                chunkInfos);

            deltaManifest = deltaManifest with
            {
                BaseReleaseId = diffRelease.Id.ToString(),
                TargetReleaseId = release.Id.ToString(),
            };

            // Every entry of a diff archive carries its content hash like a full download does, so
            // the same verifier accepts both: the manifest's is computed here, a chunk's is its
            // address, and a file's is the file hash its entry is named after. No legacy .hash
            // sidecars: diff archives never had them.
            var deltaManifestBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(deltaManifest));
            currentEntry = "delta-manifest.json";
            await tarWriter.WriteFileAsync("delta-manifest.json", deltaManifestBytes, release.CreatedAt.UtcDateTime,
                ReleaseArchiveFormat.FileAttributes(IngestContentValidator.HashChunk(deltaManifestBytes)));

            foreach (var newChunks in newChunkChecksums)
            {
                currentEntry = $"chunks/{newChunks.ToHexString()}";

                // Verified by the store against its hash; this is past the first write, so a
                // missing chunk is a failed download, not a 404.
                var chunkData = await ReadChunkAsync(newChunks, chunkStoreService, repo.ChunkStore, ct);

                await tarWriter.WriteFileAsync(currentEntry, chunkData, release.CreatedAt.UtcDateTime,
                    ReleaseArchiveFormat.FileAttributes(newChunks));
            }

            foreach (var newFileChecksum in newFileChecksums)
            {
                var fileDefinition = fileChunkMap[newFileChecksum];
                var fileLength = fileDefinition.Sum(x => (long)x.Length);
                currentEntry = $"files/{newFileChecksum.ToHexString()}";

                await tarWriter.WriteFileAsync(currentEntry, async outputStream =>
                {
                    using var verifier = new FileContentVerifier(newFileChecksum, fileLength, currentEntry);

                    for (var i = 0; i < fileDefinition.Count; i++)
                    {
                        var chunkData = await ReadChunkAsync(fileDefinition[i].Hash, chunkStoreService, repo.ChunkStore, ct);

                        var slice = chunkData.AsMemory(0, fileDefinition[i].Length);
                        verifier.Append(slice.Span);
                        await outputStream.WriteAsync(slice);
                    }

                    verifier.Verify();
                }, fileLength, release.CreatedAt.UtcDateTime, ReleaseArchiveFormat.FileAttributes(newFileChecksum));
            }
        }
        else
        {
            // Every path the archive will hold, so a legacy .hash sidecar is never written on top
            // of a release file of the same name (see ReleaseArchiveFormat).
            var archivePaths = ReleaseArchiveFormat.NewPathSet(
                opaqueArtifacts.Select(a => ArchivePathFor(a.ComponentName, a.RelativePath, component)));

            foreach (var artifactEntry in opaqueArtifacts)
            {
                var contentHash = artifactEntry.Backing.ContentHash
                                  ?? throw new InvalidOperationException($"Opaque artifact '{artifactEntry.Artifact.Path}' has no storage key.");

                var relativePath = ArchivePathFor(artifactEntry.ComponentName, artifactEntry.RelativePath, component);
                var totalSize = artifactEntry.Backing.Length
                                ?? throw new InvalidOperationException($"Opaque artifact '{artifactEntry.Artifact.Path}' has no length.");

                var fileHash = storageKeyToFileHash[contentHash];
                currentEntry = relativePath;

                await tarWriter.WriteFileAsync(relativePath, async outputStream =>
                {
                    var currentFileChunkMap = fileChunkMap[contentHash];

                    var chunksByIndex = new Dictionary<int, Hash32>(currentFileChunkMap.Count);
                    for (var i = 0; i < currentFileChunkMap.Count; i++)
                        chunksByIndex[i] = currentFileChunkMap[i].Hash;

                    var chunkRefs = BuildSequentialChunkRefs(currentFileChunkMap);

                    // Each chunk is verified by the store; this proves they add up to the file —
                    // the right chunks, in the right order, all of them. Checked before the
                    // .hash entry below is written, so a bad file never gets a sidecar.
                    using var verifier = new FileContentVerifier(fileHash, totalSize, relativePath);

                    await WriteChunksWindowedAsync(
                        outputStream,
                        chunkRefs,
                        chunksByIndex,
                        chunkStoreService,
                        repo.ChunkStore,
                        verifier,
                        windowSize: 32);

                    verifier.Verify();
                }, totalSize, release.CreatedAt.UtcDateTime, ReleaseArchiveFormat.FileAttributes(fileHash));

                // For clients that predate the pax hash attribute; skipped where it would collide.
                if (ReleaseArchiveFormat.CanWriteSidecar(relativePath, archivePaths))
                {
                    await tarWriter.WriteFileAsync(relativePath + ReleaseArchiveFormat.SidecarSuffix, fileHash.GetBytes(),
                        release.CreatedAt.UtcDateTime, ReleaseArchiveFormat.SidecarAttributes(relativePath));
                }
            }
        }

        return null;
        }
    }

    /// <summary>The path a file is written under in the download archive.</summary>
    /// <remarks>
    /// The single place the archive path is computed: the sidecar-collision set and the entry name
    /// both come from here, so they cannot drift. The rules live in <see cref="ToArchivePath"/>.
    /// </remarks>
    private static string ArchivePathFor(string componentName, string relativePath, string? component)
        => ToArchivePath(componentName, relativePath, component);

    /// <summary>
    /// Reads the release definition a release row names. Its absence is not a 404 — the release
    /// exists, the client asked for it correctly, and the store lost its definition — so it is
    /// raised as a <see cref="ReleasePackageIntegrityException"/>, which
    /// <c>ReleaseIntegrityErrorMiddleware</c> logs and answers like a corrupt definition. The diff
    /// path reaches this after the archive writer exists but before anything is written, so the
    /// middleware still gets to set the status code.
    /// </summary>
    private static async Task<byte[]> ReadReleaseDefinitionAsync(IChunkStoreService chunkStoreService, ChunkStore store, Hash32 definitionChecksum, Guid releaseId)
    {
        var hash = definitionChecksum.ToHexString();
        try
        {
            return await chunkStoreService.RetrieveReleasePackageAsync(store, hash)
                   ?? throw ReleasePackageIntegrityException.Missing(hash, releaseId.ToString());
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw ReleasePackageIntegrityException.Missing(hash, releaseId.ToString(), ex);
        }
    }

    private static void LogIntegrityFailure(ILogger logger, ContentIntegrityException ex, Repository repo, Release release, string? target)
    {
        logger.LogError(ex,
            "INTEGRITY FAILURE serving release {ReleaseId} ({Repository} {Version}) from chunk store {ChunkStoreName} ({ChunkStoreId}): " +
            "{Kind} {ExpectedHash} failed integrity verification (actual hash {ActualHash}) while serving '{Entry}': {Reason} The download was refused " +
            "or aborted; the stored data needs repair.",
            release.Id, repo.Name, release.Version, repo.ChunkStore.Name, repo.ChunkStoreId,
            ex.Kind, ex.Expected.ToHexString(), ex.Actual?.ToHexString() ?? "n/a", target ?? "(before streaming)", ex.Message);
    }

    private static IResult IntegrityProblem(ContentIntegrityException ex)
        => Results.Problem(
            title: "Stored content failed integrity verification",
            detail: $"{ex.Kind} {ex.Expected.ToHexString()} does not match its content hash. The download was refused " +
                    "instead of serving wrong bytes; the server log has the details.",
            statusCode: StatusCodes.Status500InternalServerError,
            extensions: new Dictionary<string, object?>
            {
                [ReleaseIntegrityErrorMiddleware.IntegrityCodeExtension] = "stored-content-corrupt",
                ["objectHash"] = ex.Expected.ToHexString()
            });

    /// <summary>
    /// Reports egress without letting a meter failure break the download. A dropped meter event
    /// is lost revenue; an exception escaping here would be a failed customer download, which is
    /// worse.
    /// </summary>
    private static void RecordEgressSafely(IUsageMeteringService metering, ITrafficRecorder traffic, ILogger logger, Guid tenantId, long bytes)
    {
        try
        {
            metering.RecordEgress(tenantId, bytes);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Billing: failed to record egress meter event for {Bytes} bytes", bytes);
        }

        // Recorded separately from the meter, and after it, so a billing provider that throws
        // still leaves the operator's own traffic chart intact.
        traffic.RecordEgress(tenantId, bytes);
    }

    /*private static async Task<IResult> GetReleaseStreamAsync(Guid id, string? component, string? file, Guid? diffReleaseId, HttpResponse response, BinStashDbContext db, CancellationToken ct)
    {
        try
        {
            response.ContentType = "application/vnd.binstash.release-stream";
            response.Headers.ContentEncoding = "identity";
            response.StatusCode = StatusCodes.Status200OK;
        
            var plan = await BuildApplyPlanAsync(id, diffReleaseId, component, file, db, ct);
        
            var fileName =
                $"{(component != null ? $"component-{component}-" : "release-")}{id}" +
                $"{(diffReleaseId != null ? ".diff" : "")}.brs";

            response.Headers.ContentDisposition = new System.Net.Mime.ContentDisposition
            {
                FileName = fileName,
                Inline = false
            }.ToString();
            
            await using var writer = new ReleaseStreamWriter(response.Body);

            await writer.WritePreambleAsync(ct);

            await writer.WriteReleaseHeaderAsync(new ReleaseHeaderPayload
            {
                ReleaseId = plan.ReleaseId.ToString(),
                BasisReleaseId = plan.BasisReleaseId?.ToString() ?? string.Empty,
                FileCount = (ulong)plan.Files.Count,
                Flags = plan.BasisReleaseId is null ? 0UL : 1UL
            }, ct);

            foreach (var planFile in plan.Files)
            {
                ct.ThrowIfCancellationRequested();

                await writer.WriteFileStartAsync(new FileStartPayload
                {
                    FileId = 0, // not used yet; path is enough for now
                    RelativePath = planFile.RelativePath,
                    FinalLength = (ulong)planFile.Length,
                    FinalHash = planFile.FileHash.GetBytes(),
                    UnixMode = 0
                }, ct);

                foreach (var op in planFile.Operations.OrderBy(x => x.OutputOffset))
                {
                    switch (op)
                    {
                        case InlineWriteOp inline:
                            await writer.WriteInlineDataAsync(new InlineDataPayload
                            {
                                FileId = 0,
                                OutputOffset = (ulong)inline.OutputOffset,
                                Encoding = 0, // raw
                                LogicalLength = (ulong)inline.Length,
                                Data = inline.Bytes
                            }, ct);
                            break;

                        case CopyFromBasisOp copy:
                            await writer.WriteCopyFromBasisAsync(new CopyFromBasisPayload
                            {
                                FileId = 0,
                                OutputOffset = (ulong)copy.OutputOffset,
                                BasisPath = copy.BasisRelativePath,
                                BasisOffset = (ulong)copy.BasisOffset,
                                Length = (ulong)copy.Length
                            }, ct);
                            break;

                        default:
                            throw new NotSupportedException($"Unsupported apply op type: {op.GetType().Name}");
                    }
                }

                await writer.WriteFileEndAsync(new FileEndPayload
                {
                    FileId = 0
                }, ct);

                await response.Body.FlushAsync(ct);
            }

            await writer.WriteEndOfStreamAsync(ct);
            await response.Body.FlushAsync(ct);

            return Results.Empty;
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(ex.Message);
        }
        catch (FileNotFoundException ex)
        {
            return Results.NotFound(ex.Message);
        }
    }*/
    
    private static async Task WriteChunksWindowedAsync(Stream outputStream, IReadOnlyList<ChunkRef> chunkRefs, IReadOnlyDictionary<int, Hash32> chunksByIndex, IChunkStoreService chunkStoreService, ChunkStore store, FileContentVerifier verifier, int windowSize = 32, CancellationToken cancellationToken = default)
    {
        if (windowSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(windowSize), "Window size must be greater than 0.");

        // Maps absolute chunk position in chunkRefs -> in-flight read task
        var inFlight = new Dictionary<int, Task<byte[]>>(windowSize);

        Task<byte[]> StartReadAsync(int position)
        {
            var chunkRef = chunkRefs[position];
            if (!chunksByIndex.TryGetValue(chunkRef.Index, out var checksum))
                throw new KeyNotFoundException($"No checksum found for chunk index {chunkRef.Index}.");

            return ReadChunkAsync(checksum, chunkStoreService, store, cancellationToken);
        }

        // Prime the pipeline
        var initialCount = Math.Min(windowSize, chunkRefs.Count);
        for (var i = 0; i < initialCount; i++)
            inFlight[i] = StartReadAsync(i);

        // Consume in order, topping up the window as we go
        for (var nextToWrite = 0; nextToWrite < chunkRefs.Count; nextToWrite++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var chunkData = await inFlight[nextToWrite].ConfigureAwait(false);
            inFlight.Remove(nextToWrite);

            verifier.Append(chunkData);
            await outputStream.WriteAsync(chunkData, cancellationToken).ConfigureAwait(false);

            var nextToSchedule = nextToWrite + windowSize;
            if (nextToSchedule < chunkRefs.Count)
                inFlight[nextToSchedule] = StartReadAsync(nextToSchedule);
        }
    }

    /// <summary>
    /// Reads a chunk for the archive. Every way the store can fail to produce it — not indexed, its
    /// pack gone, a corrupt entry, another chunk's bytes — surfaces as a
    /// <see cref="ContentIntegrityException"/> naming the chunk, so the failure is logged as an
    /// integrity failure and the chunk's catalogue row is removed (see
    /// <see cref="ForgetDamagedObjectAsync"/>). An I/O error that says nothing about the data (a
    /// sharing violation) is passed through unchanged.
    /// </summary>
    private static async Task<byte[]> ReadChunkAsync(Hash32 checksum, IChunkStoreService chunkStoreService, ChunkStore store, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        byte[]? chunkData;
        try
        {
            chunkData = await chunkStoreService.RetrieveChunkAsync(store, checksum.ToHexString()).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not ContentIntegrityException && StoredContentCheck.IsDamage(ex))
        {
            throw new ContentIntegrityException(ContentObjectKind.Chunk, checksum, null,
                $"Chunk {checksum.ToHexString()} could not be read from the chunk store ({ex.GetType().Name}: {ex.Message}).");
        }

        return chunkData ?? throw new ContentIntegrityException(ContentObjectKind.Chunk, checksum, null,
            $"Chunk {checksum.ToHexString()} is not in the chunk store.");
    }

    /// <summary>Reads a file definition for the archive; damage surfaces as in <see cref="ReadChunkAsync"/>.</summary>
    private static async Task<byte[]> ReadFileDefinitionAsync(IChunkStoreService chunkStoreService, ChunkStore store, Hash32 fileHash)
    {
        byte[]? blob;
        try
        {
            blob = await chunkStoreService.RetrieveFileDefinitionAsync(store, fileHash.ToHexString()).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not ContentIntegrityException && StoredContentCheck.IsDamage(ex))
        {
            throw new ContentIntegrityException(ContentObjectKind.FileDefinition, fileHash, null,
                $"File definition {fileHash.ToHexString()} could not be read from the chunk store ({ex.GetType().Name}: {ex.Message}).");
        }

        return blob ?? throw new ContentIntegrityException(ContentObjectKind.FileDefinition, fileHash, null,
            $"File definition {fileHash.ToHexString()} is not in the chunk store.");
    }

    /// <summary>
    /// Fills in every chunk's length from the catalogue. A chunk without a row was found missing or
    /// damaged earlier (its row removed so the next publish re-uploads it) or was never stored.
    /// With <paramref name="requireAll"/> (the diff download, which computes its manifest from the
    /// lengths) that is an integrity failure, not a missing file; otherwise the length stays
    /// unknown (-1) and the chunk read decides.
    /// </summary>
    private static void FillChunkLengths(IEnumerable<List<(Hash32 Hash, int Length)>> chunkLists, IReadOnlyDictionary<Hash32, int> chunkInfoMap, bool requireAll)
    {
        foreach (var chunkList in chunkLists)
        {
            for (var i = 0; i < chunkList.Count; i++)
            {
                if (!chunkInfoMap.TryGetValue(chunkList[i].Hash, out var chunkLength))
                {
                    if (!requireAll)
                        continue;

                    throw new ContentIntegrityException(ContentObjectKind.Chunk, chunkList[i].Hash, null,
                        $"Chunk {chunkList[i].Hash.ToHexString()} is not in the catalogue: it was found missing or damaged earlier, " +
                        "or was never stored. Publishing a release that contains the same content stores it again.");
                }

                chunkList[i] = (chunkList[i].Hash, chunkLength);
            }
        }
    }

    /// <summary>
    /// Removes the catalogue row of an object a download found missing or damaged.
    /// </summary>
    /// <remarks>
    /// The row is what tells a publishing client the object is already stored. Without it, the
    /// next publish of the same content is asked for the object again (files/missing reports a
    /// definition whose chunks lack rows; chunks/missing reports the chunk) and the upload stores a
    /// fresh copy that the index is repointed to — the store never deduplicates against a damaged
    /// entry. This is how a corruption found by a download is remembered across restarts without a
    /// schema change. Only definitive damage gets here (see <see cref="StoredContentCheck.IsDamage"/>);
    /// a failure to remove the row is logged and never fails the response further.
    /// </remarks>
    private static async Task ForgetDamagedObjectAsync(BinStashDbContext db, Repository repo, ContentIntegrityException ex, ILogger logger)
    {
        try
        {
            var removed = ex.Kind == ContentObjectKind.Chunk
                ? await CatalogueRows.ForgetChunksAsync(db, repo.ChunkStoreId, [ex.Expected])
                : await CatalogueRows.ForgetFileDefinitionsAsync(db, repo.ChunkStoreId, [ex.Expected]);

            if (removed > 0)
            {
                logger.LogWarning(
                    "Chunk store {ChunkStoreName} ({ChunkStoreId}): removed the catalogue row of damaged {Kind} {Hash}; the next publish of " +
                    "content that contains it uploads it again and repairs the store",
                    repo.ChunkStore.Name, repo.ChunkStoreId, ex.Kind, ex.Expected.ToHexString());
            }
        }
        catch (Exception forgetError) when (forgetError is not OperationCanceledException)
        {
            logger.LogError(forgetError, "Could not remove the catalogue row of damaged {Kind} {Hash}", ex.Kind, ex.Expected.ToHexString());
        }
    }
    
    /// <summary>
    /// Picks the variant a download refers to.
    /// </summary>
    /// <remarks>
    /// A caller that names no target gets the only variant when there is only one — which is every
    /// release published before targets existed, and every single-target release since. Once a
    /// release has more than one, there is no defensible default: silently serving the first would
    /// hand someone a Windows build on Linux. So it asks, and lists what there is to choose from.
    /// </remarks>
    private static async Task<(ReleaseVariant? Variant, IResult? Error)> ResolveVariantAsync(BinStashDbContext db, Guid releaseId, string? target)
    {
        var variants = await db.ReleaseVariants
            .AsNoTracking()
            .Where(v => v.ReleaseId == releaseId)
            .OrderBy(v => v.TargetKey)
            .ToListAsync();

        if (variants.Count == 0)
            return (null, Results.NotFound("Release has no variants."));

        if (!string.IsNullOrWhiteSpace(target))
        {
            if (!ReleaseTarget.TryCanonicalize(target, out var canonical, out var error))
                return (null, Results.BadRequest(error));

            var match = variants.FirstOrDefault(v => v.TargetKey == canonical);
            if (match is null)
            {
                return (null, Results.NotFound(
                    $"Release has no '{canonical}' variant. Available: {string.Join(", ", variants.Select(v => v.TargetKey))}."));
            }

            return (match, null);
        }

        if (variants.Count == 1)
            return (variants[0], null);

        return (null, Results.BadRequest(
            $"This release has {variants.Count} variants, so a target must be specified. " +
            $"Available: {string.Join(", ", variants.Select(v => v.TargetKey))}."));
    }

    /// <summary>
    /// The path a file gets inside the downloaded tar. A whole-release download prefixes the
    /// component; the default component's relative path is already the full root-relative path
    /// (see <see cref="GetRelativePathWithinComponent"/>), so prefixing it would add a folder level.
    /// </summary>
    internal static string ToArchivePath(string componentName, string relativePath, string? requestedComponent)
    {
        var path = relativePath.Replace('\\', '/');
        if (string.IsNullOrEmpty(requestedComponent) && !ReleaseComponents.IsDefault(componentName))
            path = $"{componentName}/{path}";

        return path;
    }

    internal static List<(string ComponentName, string RelativePath, OutputArtifact Artifact)> ResolveDownloadArtifacts(ReleasePackage releasePackage, string? component, string? file)
    {
        var artifacts = releasePackage.OutputArtifacts
            .Where(x => x.Kind == OutputArtifactKind.File)
            .Select(x => (
                x.ComponentName,
                RelativePath: GetRelativePathWithinComponent(x),
                Artifact: x))
            .ToList();

        if (!string.IsNullOrEmpty(component))
        {
            artifacts = artifacts
                .Where(x => x.ComponentName.Equals(component, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (!string.IsNullOrEmpty(file) && !string.IsNullOrEmpty(component))
        {
            artifacts = artifacts
                .Where(x =>
                    x.ComponentName.Equals(component, StringComparison.OrdinalIgnoreCase) &&
                    x.RelativePath.Equals(file, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        return artifacts;
    }

    private static string GetRelativePathWithinComponent(OutputArtifact artifact)
    {
        var normalizedPath = artifact.Path.Replace('\\', '/').TrimStart('/');
        var normalizedComponent = artifact.ComponentName.Replace('\\', '/').Trim('/');

        if (string.IsNullOrWhiteSpace(normalizedComponent) ||
            normalizedComponent.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            return normalizedPath;
        }

        var prefix = normalizedComponent + "/";
        if (normalizedPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return normalizedPath[prefix.Length..];

        return normalizedPath;
    }

    private static List<(string Component, ReleaseFile File)> ToLegacyDeltaFiles(
        IEnumerable<(string ComponentName, string RelativePath, OutputArtifact Artifact, OpaqueBlobBacking Backing)> artifacts,
        IReadOnlyDictionary<Hash32, Hash32> contentHashToFileHash)
    {
        return artifacts
            .Select(x => (
                Component: x.ComponentName,
                File: new ReleaseFile
                {
                    Name = x.RelativePath.Replace('\\', '/'),
                    Hash = x.Backing.ContentHash.HasValue && contentHashToFileHash.TryGetValue(x.Backing.ContentHash.Value, out var fh) ? fh : default,
                    Chunks = new List<DeltaChunkRef>()
                }))
            .ToList();
    }

    private static List<ChunkRef> BuildSequentialChunkRefs(List<(Hash32 Hash, int Length)> chunkMap)
    {
        var result = new List<ChunkRef>(chunkMap.Count);
        long offset = 0;

        for (var i = 0; i < chunkMap.Count; i++)
        {
            var (_, length) = chunkMap[i];
            result.Add(new ChunkRef
            {
                Index = i,
                Offset = offset,
                Length = length
            });
            offset += length;
        }

        return result;
    }


}
