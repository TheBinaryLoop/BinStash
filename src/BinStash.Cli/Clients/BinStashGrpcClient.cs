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

using BinStash.Contracts.Hashing;
using BinStash.Core.Chunking;
using BinStash.Core.Compression;
using BinStash.Core.Ingestion;
using BinStash.Core.Serialization.Utils;
using BinStash.Grpc;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using System.Threading.Channels;
using ZstdNet;

namespace BinStash.Cli.Clients;

public sealed class BinStashGrpcClient
{
    private readonly IngestService.IngestServiceClient _ingestClient;
    private readonly Func<Task<string>> _authTokenFactory;
    private readonly string _authScheme;
    private readonly Func<string, CancellationToken, Task<string>>? _tokenRenewer;


    /// <param name="tokenRenewer">
    /// For a stored sign-in: renews a refused access token (see <see cref="Auth.AuthHeaderHandler"/>).
    /// An upload the server refuses as <see cref="StatusCode.Unauthenticated"/> is then run once
    /// more with the renewed token. Null for <c>--token</c> and <c>--api-key</c>.
    /// </param>
    public BinStashGrpcClient(string rootUrl, Func<Task<string>> authTokenFactory, string authScheme = "Bearer", Func<string, CancellationToken, Task<string>>? tokenRenewer = null)
    {
        _authTokenFactory = authTokenFactory;
        _authScheme = authScheme;
        _tokenRenewer = tokenRenewer;
        var channel = GrpcChannel.ForAddress(rootUrl);
        _ingestClient = new IngestService.IngestServiceClient(channel);
    }

    /// <summary>
    /// Runs <paramref name="attempt"/> with the current token. If the server refuses it as
    /// unauthenticated and the token can be renewed, renews it and runs the whole attempt once
    /// more. A client-streaming call cannot be resumed, so the attempt starts over; the ingest
    /// session accepts chunks and file definitions it already has.
    /// </summary>
    internal static async Task RunWithRenewalAsync(
        Func<Task<string>> authTokenFactory,
        string authScheme,
        Func<string, CancellationToken, Task<string>>? tokenRenewer,
        Func<string, Task> attempt,
        CancellationToken cancellationToken)
    {
        var token = await authTokenFactory();
        try
        {
            await attempt(token);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unauthenticated
                                      && tokenRenewer is not null
                                      && string.Equals(authScheme, "Bearer", StringComparison.OrdinalIgnoreCase))
        {
            var renewed = await tokenRenewer(token, cancellationToken);
            await attempt(renewed);
        }
    }

    public Task UploadFileDefinitionsAsync(Guid repoId, Guid ingestSessionId, Dictionary<Hash32, (List<Hash32> Chunks, long Length)> fileDefinitionsToUpload, int batchSize = 1000, Func<int, int, Task>? progressCallback = null, Func<UploadFileDefinitionsReply, Task>? completedCallback = null,  CancellationToken cancellationToken = default)
        => RunWithRenewalAsync(_authTokenFactory, _authScheme, _tokenRenewer,
            token => UploadFileDefinitionsAttemptAsync(token, repoId, ingestSessionId, fileDefinitionsToUpload, batchSize, progressCallback, completedCallback, cancellationToken),
            cancellationToken);

    private async Task UploadFileDefinitionsAttemptAsync(string token, Guid repoId, Guid ingestSessionId, Dictionary<Hash32, (List<Hash32> Chunks, long Length)> fileDefinitionsToUpload, int batchSize, Func<int, int, Task>? progressCallback, Func<UploadFileDefinitionsReply, Task>? completedCallback, CancellationToken cancellationToken)
    {
        var total = fileDefinitionsToUpload.Count;
        var uploaded = 0;

        var headers = new Metadata
        {
            { "authorization", $"{_authScheme} {token}" },
            { "x-ingest-session-id", ingestSessionId.ToString() },
            { "x-repo-id", repoId.ToString() }
        };

        using var call = _ingestClient.UploadFileDefinitions(headers: headers, cancellationToken: cancellationToken);

        foreach (var batch in fileDefinitionsToUpload.Chunk(batchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var payload = await FileDefinitionBatchCodec.EncodeAsync(batch, cancellationToken);

            await call.RequestStream.WriteAsync(new UploadFileDefinitionsRequest
            {
                // bytes: May contain any arbitrary sequence of bytes no longer than 2^32.
                Payload = ByteString.CopyFrom(payload)
            }, cancellationToken);

            uploaded += batch.Length;

            if (progressCallback != null)
                await progressCallback(uploaded, total);
        }

        await call.RequestStream.CompleteAsync();

        var reply = await call.ResponseAsync.ConfigureAwait(false);

        if (completedCallback != null)
            await completedCallback(reply);
    }
    
    public Task UploadChunksAsync(Guid repoId, Guid ingestSessionId, IChunker chunker, IEnumerable<ChunkMapEntry> chunksToUpload, Func<int, int, Task>? progressCallback = null, Func<UploadChunksReply, Task>? completedCallback = null, CancellationToken cancellationToken = default)
    {
        var chunkList = chunksToUpload as IList<ChunkMapEntry> ?? chunksToUpload.ToList();
        return RunWithRenewalAsync(_authTokenFactory, _authScheme, _tokenRenewer,
            token => UploadChunksAttemptAsync(token, repoId, ingestSessionId, chunker, chunkList, progressCallback, completedCallback, cancellationToken),
            cancellationToken);
    }

    private async Task UploadChunksAttemptAsync(string token, Guid repoId, Guid ingestSessionId, IChunker chunker, IList<ChunkMapEntry> chunkList, Func<int, int, Task>? progressCallback, Func<UploadChunksReply, Task>? completedCallback, CancellationToken callerToken)
    {
        var total = chunkList.Count;
        var uploaded = 0;

        // Per attempt: a refused attempt must stop its producer, which would otherwise wait
        // forever on a channel nobody reads any more.
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        var cancellationToken = attemptCts.Token;

        var headers = new Metadata
        {
            { "authorization", $"{_authScheme} {token}" },
            { "x-ingest-session-id", ingestSessionId.ToString() },
            { "x-repo-id", repoId.ToString() }
        };

        using var call = _ingestClient.UploadChunks(headers: headers, cancellationToken: cancellationToken);

        // Pipeline: a producer loads chunk data from disk into a bounded channel while
        // the consumer writes loaded messages to the gRPC stream concurrently,
        // hiding I/O latency behind network writes.
        const int pipelineDepth = 4;
        var channel = Channel.CreateBounded<(ChunkMapEntry Entry, byte[] Data)>(
            new BoundedChannelOptions(pipelineDepth) { SingleReader = true, SingleWriter = true });

        // Producer: load chunks from disk and push into the channel.
        var producer = Task.Run(async () =>
        {
            try
            {
                foreach (var chunk in chunkList)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var data = (await chunker.LoadChunkDataAsync(chunk, cancellationToken)).Data;
                    await channel.Writer.WriteAsync((chunk, data), cancellationToken);
                }
            }
            finally
            {
                channel.Writer.Complete();
            }
        }, cancellationToken);

        try
        {
            // Consumer: read from channel and send via gRPC.
            await foreach (var (chunk, data) in channel.Reader.ReadAllAsync(cancellationToken))
            {
                await call.RequestStream.WriteAsync(new UploadChunkRequest
                {
                    Checksum = ByteString.CopyFrom(chunk.Checksum.GetBytes()),
                    Data = ByteString.CopyFrom(data)
                }, cancellationToken);

                uploaded++;

                if (progressCallback != null)
                    await progressCallback(uploaded, total);
            }

            await producer; // propagate any producer exception

            await call.RequestStream.CompleteAsync();

            var reply = await call.ResponseAsync.ConfigureAwait(false);

            if (completedCallback != null)
                await completedCallback(reply);
        }
        finally
        {
            // Only still running when the attempt failed; that failure is what is reported.
            if (!producer.IsCompleted)
            {
                await attemptCts.CancelAsync();
                try { await producer.ConfigureAwait(false); }
                catch (Exception) { /* cancelled along with the failed attempt */ }
            }
        }
    }
}