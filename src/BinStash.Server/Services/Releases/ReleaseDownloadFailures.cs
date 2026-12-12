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

using BinStash.Core.Storage;
using Microsoft.Extensions.Caching.Memory;

namespace BinStash.Server.Services.Releases;

/// <summary>
/// Remembers, for a short while, which release downloads were aborted because stored content
/// failed integrity verification, so the client can find out why its transfer broke off.
/// </summary>
/// <remarks>
/// <para>
/// Once a download has started streaming, the status code is gone; the server can only abort the
/// connection, and the client sees a cut transfer that could equally be a network fault. Every
/// download response therefore carries <see cref="DownloadIdHeader"/>, sent before the first body
/// byte. When an integrity failure aborts it, the failure is recorded here under that id first,
/// and a client that sees its transfer cut asks the failure endpoint for that id: it answers with
/// the same integrity problem a refusal before streaming would have sent, or 404.
/// </para>
/// <para>
/// In-process and short-lived by design: on a multi-node deployment the lookup may reach another
/// node and get 404, and the client then reports a generic transfer failure, which is what it did
/// before. Older clients ignore the header and see no difference at all.
/// </para>
/// </remarks>
public sealed class ReleaseDownloadFailures(IMemoryCache cache)
{
    /// <summary>Response header naming a download, for <c>…/download/{downloadId}/failure</c>.</summary>
    public const string DownloadIdHeader = "X-BinStash-Download-Id";

    /// <summary>How long a failure is kept; a client asks right after its transfer broke off.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromMinutes(15);

    private sealed record Key(Guid DownloadId);

    private sealed record Entry(Guid TenantId, Guid ReleaseId, ContentIntegrityException Failure);

    /// <summary>Records that download <paramref name="downloadId"/> was aborted by <paramref name="failure"/>.</summary>
    public void Record(Guid downloadId, Guid tenantId, Guid releaseId, ContentIntegrityException failure)
        => cache.Set(new Key(downloadId), new Entry(tenantId, releaseId, failure), new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = Retention,
            Size = 1
        });

    /// <summary>
    /// The integrity failure that aborted download <paramref name="downloadId"/> of release
    /// <paramref name="releaseId"/> in tenant <paramref name="tenantId"/>; <c>null</c> if there was
    /// none, it has expired, or the id belongs to another tenant or release.
    /// </summary>
    public ContentIntegrityException? Find(Guid downloadId, Guid tenantId, Guid releaseId)
        => cache.TryGetValue(new Key(downloadId), out Entry? entry)
           && entry is not null && entry.TenantId == tenantId && entry.ReleaseId == releaseId
            ? entry.Failure
            : null;
}
