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

using Grpc.Core;

namespace BinStash.Cli.Services.Releases;

/// <summary>
/// Recovers a publish from chunks the server's store lost after cataloguing them.
/// </summary>
/// <remarks>
/// The CLI uploads only the chunks the server reports missing, and the server answers that from
/// its catalogue. When the store has lost a catalogued chunk, the file definition that needs it is
/// refused with <c>DATA_LOSS</c> and the trailer <see cref="TrailerKey"/>; the server has by then
/// dropped the stale catalogue rows, so asking for the missing chunks again returns them. Uploading
/// those and retrying the definitions completes the publish. Each attempt can surface further lost
/// chunks in later definition batches, hence more than one retry.
/// </remarks>
public static class LostChunkRecovery
{
    /// <summary>Trailer the server sets on a <c>DATA_LOSS</c> it can recover from by re-upload.</summary>
    public const string TrailerKey = "binstash-lost-chunks";

    /// <summary>Upload attempts for the file definitions, the first included.</summary>
    public const int MaxAttempts = 5;

    /// <summary>Whether <paramref name="ex"/> is the server's "re-upload these chunks and retry".</summary>
    public static bool IsRecoverableLostChunkReport(RpcException ex)
        => ex.StatusCode == StatusCode.DataLoss && ex.Trailers.Get(TrailerKey) is not null;

    /// <summary>
    /// Runs <paramref name="uploadFileDefinitions"/>; when the server reports recoverable lost
    /// chunks, runs <paramref name="reuploadMissingChunks"/> (which must ask the server which chunks
    /// are missing and upload them, returning how many) and tries again.
    /// </summary>
    public static async Task UploadFileDefinitionsAsync(
        Func<Task> uploadFileDefinitions,
        Func<Task<int>> reuploadMissingChunks,
        Action<string>? log = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await uploadFileDefinitions();
                return;
            }
            catch (RpcException ex) when (IsRecoverableLostChunkReport(ex) && attempt < MaxAttempts)
            {
                log?.Invoke($"The server's chunk store lost data this release needs: {ex.Status.Detail} " +
                            $"Re-uploading the chunks it now reports missing (attempt {attempt + 1} of {MaxAttempts}).");

                // Nothing reported missing means a retry would fail the same way.
                if (await reuploadMissingChunks() == 0)
                    throw;
            }
        }
    }
}
