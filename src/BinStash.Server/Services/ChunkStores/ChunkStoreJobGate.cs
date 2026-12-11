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
using System.Text.Json;
using BinStash.Core.Entities;
using BinStash.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace BinStash.Server.Services.ChunkStores;

/// <summary>
/// The one place that decides whether a store-wide maintenance job may be queued for a chunk
/// store. Garbage collection, index rebuild, verify and release upgrade are mutually exclusive
/// per store: while any one of them is pending or running, none of the four is admitted.
/// </summary>
/// <remarks>
/// <para>Why all four, pairwise:</para>
/// <list type="bullet">
///   <item><b>GC / rebuild:</b> a rebuild replaces the bucket indexes that a collection reads to
///   decide what to destroy.</item>
///   <item><b>Verify / GC, verify / rebuild:</b> both rewrite the packs and indexes the verify
///   reads, which shows up as spurious findings — and a collection reclaiming an object the
///   verify just reported bad makes its report unreproducible.</item>
///   <item><b>Release upgrade / everything:</b> the upgrade writes new release definitions that no
///   row names until its batch commits, then deletes the old ones. A collection running in
///   between can sweep a new definition as unreferenced (with a zero retention override) and
///   then the row commits pointing at a deleted file; it can also fail its mark phase, or a verify
///   can report a healthy release as affected, on an old definition the upgrade deletes under
///   it. A rebuild has no such conflict with the upgrade on its own, but keeping the four in one
///   group keeps the rule simple to state and to check.</item>
/// </list>
/// <para>
/// Check-then-enqueue is atomic. Within the process, a per-store lock spans the check and the
/// commit of the new Pending row, so two triggers arriving together (an operator and the
/// scheduler, or two clicks) cannot both pass. On PostgreSQL a transaction-scoped advisory lock
/// on the store additionally serialises the same section across processes sharing the database.
/// </para>
/// <para>
/// The store a job targets is inside its JSON payload. The candidates are narrowed by type and
/// status in the database and matched on <c>ChunkStoreId</c> in memory: there are only ever a
/// handful of active jobs, and unlike jsonb containment this works on every EF provider, which
/// is what makes the rule testable.
/// </para>
/// </remarks>
public sealed class ChunkStoreJobGate
{
    /// <summary>The job types that exclude each other per chunk store.</summary>
    public static readonly IReadOnlyList<string> ExclusiveJobTypes =
    [
        BackgroundJobTypes.ChunkStoreGc,
        BackgroundJobTypes.ChunkStoreRebuild,
        BackgroundJobTypes.ChunkStoreVerify,
        BackgroundJobTypes.ReleaseUpgrade
    ];

    private static readonly string[] ExclusiveJobTypeArray = [.. ExclusiveJobTypes];

    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _storeLocks = new();

    /// <summary>
    /// Queues a <paramref name="jobType"/> job for <paramref name="chunkStoreId"/> as a committed
    /// Pending row, unless a job of any exclusive type is already pending or running for that
    /// store — then nothing is written and the blocking job is returned instead.
    /// </summary>
    /// <remarks>
    /// The caller hands the admitted job to its worker channel afterwards. The row is committed
    /// first, so the next caller through the gate already sees it.
    /// </remarks>
    public async Task<ChunkStoreJobAdmission> TryEnqueueAsync(
        BinStashDbContext db, Guid chunkStoreId, string jobType, object jobData, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(jobData);
        if (!ExclusiveJobTypes.Contains(jobType))
            throw new ArgumentException($"'{jobType}' is not a chunk-store maintenance job type.", nameof(jobType));

        var storeLock = _storeLocks.GetOrAdd(chunkStoreId, static _ => new SemaphoreSlim(1, 1));
        await storeLock.WaitAsync(ct);
        try
        {
            // InMemory (tests) has no transactions; it also has no other process to exclude.
            await using var transaction = db.Database.IsNpgsql() ? await db.Database.BeginTransactionAsync(ct) : null;
            if (transaction is not null)
                await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({AdvisoryLockKey(chunkStoreId)})", ct);

            var blocking = await FindActiveJobAsync(db, chunkStoreId, ct);
            if (blocking is not null)
                return new ChunkStoreJobAdmission(null, blocking);

            var job = new BackgroundJob
            {
                Id = Guid.NewGuid(),
                JobType = jobType,
                Status = BackgroundJobStatus.Pending,
                JobData = JsonSerializer.Serialize(jobData, jobData.GetType()),
                CreatedAt = DateTimeOffset.UtcNow
            };

            db.BackgroundJobs.Add(job);
            await db.SaveChangesAsync(ct);

            if (transaction is not null)
                await transaction.CommitAsync(ct);

            return new ChunkStoreJobAdmission(job, null);
        }
        finally
        {
            storeLock.Release();
        }
    }

    /// <summary>
    /// The oldest pending or running job of an exclusive type for this store, or null when the
    /// store is idle.
    /// </summary>
    public static async Task<BackgroundJob?> FindActiveJobAsync(BinStashDbContext db, Guid chunkStoreId, CancellationToken ct)
    {
        var candidates = await db.BackgroundJobs
            .AsNoTracking()
            .Where(j => ExclusiveJobTypeArray.Contains(j.JobType)
                        && (j.Status == BackgroundJobStatus.Pending || j.Status == BackgroundJobStatus.Running)
                        && j.JobData != null)
            .OrderBy(j => j.CreatedAt)
            .ToListAsync(ct);

        return candidates.FirstOrDefault(j => TargetsStore(j.JobData!, chunkStoreId));
    }

    /// <summary>Operator-facing name of a job type, as used in refusal messages.</summary>
    public static string Describe(string jobType) => jobType switch
    {
        BackgroundJobTypes.ChunkStoreGc => "garbage-collection",
        BackgroundJobTypes.ChunkStoreRebuild => "rebuild",
        BackgroundJobTypes.ChunkStoreVerify => "verify",
        BackgroundJobTypes.ReleaseUpgrade => "release-upgrade",
        _ => jobType
    };

    /// <summary>The refusal an operator sees when <paramref name="requestedJobType"/> is blocked.</summary>
    public static string RefusalMessage(string requestedJobType, BackgroundJob blocking)
        => $"A {Describe(blocking.JobType)} job ({blocking.Id}) is {blocking.Status.ToString().ToLowerInvariant()} for this chunk store; " +
           $"a {Describe(requestedJobType)} job cannot be queued until it finishes. " +
           "Garbage collection, rebuild, verify and release upgrade never run at the same time on one store.";

    private static bool TargetsStore(string jobData, Guid chunkStoreId)
    {
        try
        {
            using var document = JsonDocument.Parse(jobData);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty("ChunkStoreId", out var id)
                   && id.ValueKind == JsonValueKind.String
                   && id.TryGetGuid(out var parsed)
                   && parsed == chunkStoreId;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>A stable 64-bit advisory-lock key for a store.</summary>
    private static long AdvisoryLockKey(Guid chunkStoreId)
    {
        Span<byte> bytes = stackalloc byte[16];
        chunkStoreId.TryWriteBytes(bytes);
        return BitConverter.ToInt64(bytes[..8]) ^ BitConverter.ToInt64(bytes[8..]);
    }
}

/// <summary>Outcome of <see cref="ChunkStoreJobGate.TryEnqueueAsync"/>: exactly one of the two is set.</summary>
/// <param name="Job">The queued job, when admitted.</param>
/// <param name="BlockingJob">The pending or running job that kept it out, when refused.</param>
public sealed record ChunkStoreJobAdmission(BackgroundJob? Job, BackgroundJob? BlockingJob)
{
    public bool Admitted => Job is not null;
}
