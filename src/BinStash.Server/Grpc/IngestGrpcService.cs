// Copyright (C) 2025-2026  Lukas Eßmann
// 
//      This program is free software: you can redistribute it and/or modify
//      it under the terms of the GNU Affero General Public License as published
//      by the Free Software Foundation, either version 3 of the License, or
//      (at your option) any later version.
// 
//      This program is distributed in the hope that it will be useful,
//      but WITHOUT ANY WARRANTY; without even the implied warranty of
//      MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//      GNU Affero General Public License for more details.
// 
//      You should have received a copy of the GNU Affero General Public License
//      along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System.Text;
using BinStash.Contracts.Hashing;
using BinStash.Core.Auth.Repository;
using BinStash.Core.Billing;
using BinStash.Core.Traffic;
using BinStash.Core.Compression;
using BinStash.Core.Entities;
using BinStash.Core.Ingestion;
using BinStash.Core.Serialization.Utils;
using BinStash.Infrastructure.Storage.FileDefinition;
using BinStash.Grpc;
using BinStash.Infrastructure.Data;
using BinStash.Server.Auth;
using BinStash.Server.Services.ChunkStores;
using BinStash.Server.Services.Ingest;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ZstdNet;

namespace BinStash.Server.Grpc;

public sealed class IngestGrpcService : IngestService.IngestServiceBase
{
    private readonly BinStashDbContext _db;
    private readonly IChunkStoreService _chunkStoreService;
    private readonly IAuthorizationService _authorizationService;
    private readonly IUsageMeteringService _meteringSvc;
    private readonly ITrafficRecorder _trafficRecorder;
    private readonly IGcQuarantineService _quarantine;
    private readonly ILogger<IngestGrpcService> _logger;

    public IngestGrpcService(BinStashDbContext db, IChunkStoreService chunkStoreService, IAuthorizationService authorizationService, IUsageMeteringService meteringSvc, ITrafficRecorder trafficRecorder, IGcQuarantineService quarantine, ILogger<IngestGrpcService> logger)
    {
        _db = db;
        _chunkStoreService = chunkStoreService;
        _authorizationService = authorizationService;
        _meteringSvc = meteringSvc;
        _trafficRecorder = trafficRecorder;
        _quarantine = quarantine;
        _logger = logger;
    }

    [Authorize]
    public override async Task<UploadFileDefinitionsReply> UploadFileDefinitions(IAsyncStreamReader<UploadFileDefinitionsRequest> requestStream, ServerCallContext context)
    {
        var http = context.GetHttpContext();
        var user = http.User;

        if (!user.Identity?.IsAuthenticated ?? true)
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Authentication required."));

        var ingestHeader = context.RequestHeaders.FirstOrDefault(x => x.Key == "x-ingest-session-id")?.Value;
        if (!Guid.TryParse(ingestHeader, out var ingestId))
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Missing or invalid x-ingest-session-id metadata."));

        var repoHeader = context.RequestHeaders.FirstOrDefault(x => x.Key == "x-repo-id")?.Value;
        if (!Guid.TryParse(repoHeader, out var repoId))
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Missing or invalid x-repo-id metadata."));

        var ingestSession = await _db.IngestSessions.FindAsync(ingestId);
        if (ingestSession == null)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid ingest session id."));

        var repo = await _db.Repositories.FindAsync(repoId);
        if (repo == null)
            throw new RpcException(new Status(StatusCode.NotFound, "Repository not found."));

        var authResult = await AuthChecker.CheckRepositoryPermissionAsync(http.User, _authorizationService, repo.TenantId, repo.Id, RepositoryPermission.Write);

        if (!authResult.Succeeded)
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Insufficient permissions for repository."));

        // The session must be the repository's. Write on one repository says nothing about another
        // repository's session, which this call would otherwise advance, count into and keep alive.
        if (ingestSession.RepoId != repo.Id)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid ingest session id."));

        if (ingestSession.State is IngestSessionState.Completed
            or IngestSessionState.Failed
            or IngestSessionState.Aborted
            or IngestSessionState.Expired
            || ingestSession.ExpiresAt < DateTimeOffset.UtcNow)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Ingest session is not active."));
        }

        if (ingestSession.State == IngestSessionState.Created)
            ingestSession.State = IngestSessionState.InProgress;

        var store = await _db.ChunkStores.FindAsync(repo.ChunkStoreId);
        if (store == null)
            throw new RpcException(new Status(StatusCode.NotFound, "Chunk store not found."));

        var filesSeenTotal = 0;
        var filesSeenUnique = 0;
        var filesWrittenNew = 0;
        var metadataBytesWritten = 0;

        var seenInRequest = new HashSet<Hash32>();

        while (await requestStream.MoveNext(context.CancellationToken))
        {
            var msg = requestStream.Current;
            Dictionary<Hash32, (List<Hash32> Chunks, long Length)> batch;
            try
            {
                await using var payloadStream = new MemoryStream(msg.Payload.Memory.ToArray(), writable: false);
                batch = await FileDefinitionBatchCodec.DecodeAsync(payloadStream, context.CancellationToken);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or FormatException or OverflowException or ZstdException)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, $"Malformed file definition batch: {ex.Message}"));
            }

            filesSeenTotal += batch.Count;

            var fileHashes = batch.Keys.ToList();

            var existingFiles = await _db.FileDefinitions
                .Where(x => x.ChunkStoreId == store.Id && fileHashes.Contains(x.Checksum))
                .Select(x => x.Checksum)
                .ToListAsync(context.CancellationToken);

            var existingSet = existingFiles.ToHashSet();

            // Validated before any definition of the batch is stored: the store keeps the first
            // definition written for a file hash forever, so a wrong one must never get there.
            var toStore = new List<(Hash32 FileHash, long Length, List<Hash32> Chunks)>();
            string? firstMissingChunkError = null;
            var missingChunks = new List<MissingChunk>();
            foreach (var fileDefinition in batch)
            {
                var fileHash = fileDefinition.Key;

                if (!seenInRequest.Add(fileHash))
                    continue;

                filesSeenUnique++;

                if (existingSet.Contains(fileHash))
                    continue;

                var check = await IngestContentValidator.CheckFileDefinitionAsync(
                    _chunkStoreService, store, fileHash, fileDefinition.Value.Length, fileDefinition.Value.Chunks, context.CancellationToken);
                if (check.Error is not null)
                {
                    if (check.MissingChunks.Count == 0)
                        throw new RpcException(new Status(StatusCode.InvalidArgument, check.Error));

                    // Collected across the batch; see the REST endpoint for why.
                    firstMissingChunkError ??= check.Error;
                    missingChunks.AddRange(check.MissingChunks);
                    continue;
                }

                toStore.Add((fileHash, fileDefinition.Value.Length, fileDefinition.Value.Chunks));
            }

            if (firstMissingChunkError is not null)
            {
                var lost = await LostChunkTriage.TriageAsync(_db, store, missingChunks, ingestId, repo.Id, _logger, context.CancellationToken);
                if (lost is null)
                    throw new RpcException(new Status(StatusCode.InvalidArgument, firstMissingChunkError));

                // DATA_LOSS, not INVALID_ARGUMENT: the store lost data the client had every reason to
                // believe was there. The trailer tells a current client that re-uploading the listed
                // chunks (they are now reported missing again) and retrying will succeed.
                throw new RpcException(
                    new Status(StatusCode.DataLoss, lost.Describe()),
                    new Metadata { { LostChunks.TrailerKey, lost.ListedHex() } });
            }

            // This message's store writes and the commit of its rows are one step against garbage
            // collection (audit F09), committed per message rather than at the end of the stream so
            // the step stays short.
            await using var ingestWrite = await _quarantine.EnterIngestWriteAsync(store.Id, context.CancellationToken);
            var fileDefinitionsToAdd = new List<FileDefinition>();

            foreach (var (fileHash, fileLength, chunkList) in toStore)
            {
                var record = new FileDefinitionRecord
                {
                    FileHash    = fileHash,
                    FileLength  = fileLength,
                    ChunkHashes = chunkList
                };

                var blob = record.Serialize();

                var storeResult = await _chunkStoreService.StoreFileDefinitionAsync(
                    store,
                    blob);

                if (!storeResult.Success)
                    throw new RpcException(new Status(StatusCode.Internal, $"Failed to store file definition ({fileHash.ToHexString()}) in chunk store."));

                if (!storeResult.WasNew)
                {
                    // The address was taken by an intact entry (a damaged one would have been
                    // replaced by the write). That blob predates this check or came from a crashed
                    // request; adopt it only if it is valid too, and otherwise replace it with the
                    // definition just validated.
                    var storedError = await IngestContentValidator.ValidateStoredFileDefinitionAsync(
                        _chunkStoreService, store, fileHash, blob, context.CancellationToken);
                    if (storedError is not null &&
                        await IngestContentValidator.TryReplaceStoredFileDefinitionAsync(_chunkStoreService, store, fileHash, blob, storedError, _logger) is { } replaceError)
                    {
                        throw new RpcException(new Status(StatusCode.Internal, replaceError));
                    }
                }

                if (storeResult.WasNew)
                {
                    metadataBytesWritten += storeResult.BytesWritten;
                    filesWrittenNew++;
                }

                // The catalogue said this definition was missing, so a row is owed whether or not
                // the blob turned out to be there already. It can be there without a row after a
                // crash between the two writes, or because garbage collection quarantined it —
                // which drops the row deliberately and leaves the bytes. Writing the row here is
                // what heals both cases.
                fileDefinitionsToAdd.Add(new FileDefinition
                {
                    Checksum     = fileHash,
                    ChunkStoreId = store.Id,
                    Length       = fileLength,
                });
            }

            // Re-establishing the catalogue row un-quarantines the object; leaving the tombstone
            // behind would let a later reclaim pass delete bytes this session now depends on.
            if (fileDefinitionsToAdd.Count > 0)
            {
                await _quarantine.ResurrectAsync(
                    store.Id, GcObjectCategory.FileDefinition,
                    fileDefinitionsToAdd.Select(static f => f.Checksum).ToList(),
                    context.CancellationToken);

                // A concurrent session that catalogued the same definition first is not an error,
                // and must not cost this call its other rows (see CatalogueRows).
                await CatalogueRows.SaveWithFileDefinitionRowsAsync(_db, fileDefinitionsToAdd, context.CancellationToken);
            }
        }

        ingestSession.FilesSeenTotal += filesSeenTotal;
        ingestSession.FilesSeenUnique += filesSeenUnique;
        ingestSession.FilesSeenNew += filesWrittenNew;
        ingestSession.MetadataSize += metadataBytesWritten;
        ingestSession.LastUpdatedAt = DateTimeOffset.UtcNow;
        ingestSession.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30);

        // The rows went in message by message; what is left to save is the session's counters.
        await _db.SaveChangesAsync(context.CancellationToken);

        return new UploadFileDefinitionsReply
        {
            FilesSeenTotal = filesSeenTotal,
            FilesSeenUnique = filesSeenUnique,
            FilesWrittenNew = filesWrittenNew,
            MetadataBytesWritten = metadataBytesWritten
        };
    }

    [Authorize]
    public override async Task<UploadChunksReply> UploadChunks(IAsyncStreamReader<UploadChunkRequest> requestStream, ServerCallContext context)
    {
        var http = context.GetHttpContext();
        var user = http.User;
        
        if (!user.Identity?.IsAuthenticated ?? true)
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Authentication required."));
        
        var ingestHeader = context.RequestHeaders.FirstOrDefault(x => x.Key == "x-ingest-session-id")?.Value;
        if (!Guid.TryParse(ingestHeader, out var ingestId))
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Missing or invalid x-ingest-session-id metadata."));
        
        var repoHeader = context.RequestHeaders.FirstOrDefault(x => x.Key == "x-repo-id")?.Value;
        if (!Guid.TryParse(repoHeader, out var repoId))
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Missing or invalid x-repo-id metadata."));

        var ingestSession = await _db.IngestSessions.FindAsync(ingestId);
        if (ingestSession == null)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid ingest session id."));

        var repo = await _db.Repositories.FindAsync(repoId);
        if (repo == null)
            throw new RpcException(new Status(StatusCode.NotFound, "Repository not found."));

        var authResult = await AuthChecker.CheckRepositoryPermissionAsync(http.User, _authorizationService, repo.TenantId, repo.Id, RepositoryPermission.Write);

        if (!authResult.Succeeded)
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Insufficient permissions for repository."));

        // The session must be the repository's. Write on one repository says nothing about another
        // repository's session, which this call would otherwise advance, count into and keep alive.
        if (ingestSession.RepoId != repo.Id)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid ingest session id."));

        if (ingestSession.State is IngestSessionState.Completed
            or IngestSessionState.Failed
            or IngestSessionState.Aborted
            or IngestSessionState.Expired
            || ingestSession.ExpiresAt < DateTimeOffset.UtcNow)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Ingest session is not active."));
        }

        if (ingestSession.State == IngestSessionState.Created)
            ingestSession.State = IngestSessionState.InProgress;

        var store = await _db.ChunkStores.FindAsync(repo.ChunkStoreId);
        if (store == null)
            throw new RpcException(new Status(StatusCode.NotFound, "Chunk store not found."));

        var seenInRequest = new HashSet<Hash32>();
        var newlyWrittenCompressedBytes = new Dictionary<Hash32, int>();
        var newlyWrittenLogicalBytes = new Dictionary<Hash32, int>();

        var chunksSeenTotal = 0;
        var chunksSeenUnique = 0;
        var chunksWrittenNew = 0;

        // Buffer incoming chunks and process in batches to minimise per-chunk DB round trips.
        //
        // A call is not all-or-nothing, deliberately. Each full batch is written to the store as
        // soon as it is verified, and its catalogue rows and quarantine lifts are committed right
        // after, inside one ingest step against garbage collection (the store writes and the
        // commit must not be split by a collector decision, audit F09; holding that step for the
        // whole stream would stall collection for as long as the client streams). So when a later
        // message fails (a checksum mismatch, a store error, a cancelled call), the earlier batches
        // keep their rows, the failed one leaves at most bytes without rows, and never the reverse:
        // this call never saves a row for bytes it did not store. Bytes without a row are
        // recoverable: chunks/missing still reports them missing, the client uploads them again,
        // the store deduplicates the write (WasNew=false) and the row is written then. Rows are
        // inserted conflict-tolerantly (CatalogueRows), so a row another session wrote first never
        // costs this call the rest of its rows. The session counters are saved at the end.
        const int batchSize = 64;
        var pendingBatch = new List<(Hash32 Hash, byte[] Data)>(batchSize);

        async Task FlushBatchAsync()
        {
            if (pendingBatch.Count == 0) return;

            var batchHashes = pendingBatch.Select(x => x.Hash).ToList();
            var alreadyKnownSet = await _db.Chunks
                .Where(c => c.ChunkStoreId == store.Id && batchHashes.Contains(c.Checksum))
                .Select(c => c.Checksum)
                .ToHashSetAsync(context.CancellationToken);

            // The batch's store writes and the commit of its rows are one step against garbage
            // collection (audit F09): a collector decision never falls between a chunk being found
            // already stored and its row being written.
            await using var ingestWrite = await _quarantine.EnterIngestWriteAsync(store.Id, context.CancellationToken);
            var batchRows = new List<Chunk>();

            foreach (var (hash, data) in pendingBatch)
            {
                if (alreadyKnownSet.Contains(hash))
                    continue;

                // The bytes were verified against `hash` when the message arrived.
                var (success, wasNew, bytesWritten) = await _chunkStoreService.StoreChunkAsync(store, hash.ToHexString(), data);
                if (!success)
                    throw new RpcException(new Status(StatusCode.Internal, "Failed to store chunk."));

                if (wasNew)
                {
                    newlyWrittenCompressedBytes[hash] = bytesWritten;
                    newlyWrittenLogicalBytes[hash] = data.Length;
                    chunksWrittenNew++;
                }

                // A row is owed whenever the catalogue said the chunk was missing, even if the
                // bytes were already in the pack store — see the file-definition path above for
                // the two ways that happens. Only the byte counters key off wasNew, because only
                // they are measuring what this ingest actually added.
                batchRows.Add(new Chunk
                {
                    Checksum = hash,
                    ChunkStoreId = store.Id,
                    Length = data.Length,
                    CompressedLength = bytesWritten
                });
            }

            if (batchRows.Count > 0)
            {
                // Re-establishing the catalogue row un-quarantines the object; leaving the
                // tombstone behind would let a later reclaim pass delete bytes this session now
                // depends on.
                await _quarantine.ResurrectAsync(
                    store.Id, GcObjectCategory.Chunk,
                    batchRows.Select(static c => c.Checksum).ToList(),
                    context.CancellationToken);

                // Rows another session inserted first (two builds uploading the same chunks) are
                // skipped; every other row of the batch and the quarantine lifts are kept.
                await CatalogueRows.SaveWithChunkRowsAsync(_db, batchRows, context.CancellationToken);
            }

            pendingBatch.Clear();
        }

        while (await requestStream.MoveNext(context.CancellationToken))
        {
            var msg = requestStream.Current;
            chunksSeenTotal++;

            // Billing: meter fires for ALL chunks including duplicates (per pricing policy)
            try { _meteringSvc.RecordIngest(repo.TenantId, msg.Data.Length); }
            catch (Exception ex) { _logger.LogWarning(ex, "Billing: failed to record ingest meter event"); }

            // Traffic: the same bytes, recorded for the instance's own charts. Separate from the
            // meter on purpose — this one buffers in memory and is never read to bill anyone.
            _trafficRecorder.RecordIngress(repo.TenantId, msg.Data.Length);

            if (msg.Checksum.Length != Hash32.Size)
                throw new RpcException(new Status(StatusCode.InvalidArgument, $"Chunk checksum must be {Hash32.Size} bytes."));

            if (msg.Data.IsEmpty)
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Chunk data cannot be empty."));

            var hash = new Hash32(msg.Checksum.Span);

            // Every message is verified, duplicates and already-stored chunks included, and before
            // anything of its batch is stored: bytes that do not hash to their claimed checksum
            // are a client error regardless of what the store already holds.
            var actualHash = IngestContentValidator.HashChunk(msg.Data.Span);
            if (actualHash != hash)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument,
                    $"Checksum mismatch for chunk: claimed {hash.ToHexString()}, actual {actualHash.ToHexString()}."));
            }

            if (!seenInRequest.Add(hash))
                continue;

            chunksSeenUnique++;

            pendingBatch.Add((hash, msg.Data.Memory.ToArray()));

            if (pendingBatch.Count >= batchSize)
                await FlushBatchAsync();
        }

        await FlushBatchAsync();

        ingestSession.ChunksSeenTotal += chunksSeenTotal;
        ingestSession.ChunksSeenUnique += chunksSeenUnique;
        ingestSession.ChunksSeenNew += chunksWrittenNew;
        ingestSession.NewUniqueLogicalBytes += newlyWrittenLogicalBytes.Values.Sum();
        ingestSession.NewCompressedBytes += newlyWrittenCompressedBytes.Values.Sum();
        ingestSession.LastUpdatedAt = DateTimeOffset.UtcNow;
        ingestSession.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30);

        // The rows went in batch by batch; what is left to save is the session's counters.
        await _db.SaveChangesAsync(context.CancellationToken);

        return new UploadChunksReply
        {
            ChunksSeenTotal = chunksSeenTotal,
            ChunksSeenUnique = chunksSeenUnique,
            ChunksWrittenNew = chunksWrittenNew,
            NewUniqueLogicalBytes = newlyWrittenLogicalBytes.Values.Sum(),
            NewCompressedBytes = newlyWrittenCompressedBytes.Values.Sum()
        };
    }
}
