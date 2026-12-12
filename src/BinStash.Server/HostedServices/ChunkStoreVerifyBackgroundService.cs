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

using System.Threading.Channels;
using BinStash.Core.Entities;
using BinStash.Server.Services.ChunkStores;
using Microsoft.EntityFrameworkCore;

namespace BinStash.Server.HostedServices;

/// <summary>Queue of chunk-store verify job ids.</summary>
public sealed class VerifyJobChannel
{
    public Channel<Guid> Channel { get; } = System.Threading.Channels.Channel.CreateUnbounded<Guid>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
}

/// <summary>
/// Drains <see cref="VerifyJobChannel"/> and runs verify jobs one at a time. Jobs left Pending
/// or Running by a previous process are re-queued on startup; a verify never modifies the store and only removes catalogue rows of
/// objects a re-read proves damaged (idempotent), so re-running one from the start is always safe.
/// </summary>
public sealed class ChunkStoreVerifyBackgroundService : BackgroundService
{
    private readonly VerifyJobChannel _channel;
    private readonly IServiceProvider _services;
    private readonly ILogger<ChunkStoreVerifyBackgroundService> _logger;

    public ChunkStoreVerifyBackgroundService(VerifyJobChannel channel, IServiceProvider services, ILogger<ChunkStoreVerifyBackgroundService> logger)
    {
        _channel = channel;
        _services = services;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await ResumeIncompleteJobsAsync(stoppingToken);

        try
        {
            await foreach (var jobId in _channel.Channel.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    using var scope = _services.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<ChunkStoreVerifyService>().ExecuteAsync(jobId, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Unhandled error executing verify job {JobId}", jobId);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown
        }
    }

    private async Task ResumeIncompleteJobsAsync(CancellationToken ct)
    {
        try
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<Infrastructure.Data.BinStashDbContext>();
            var ids = await db.BackgroundJobs
                .Where(j => j.JobType == BackgroundJobTypes.ChunkStoreVerify
                            && (j.Status == BackgroundJobStatus.Pending || j.Status == BackgroundJobStatus.Running))
                .OrderBy(j => j.CreatedAt)
                .Select(j => j.Id)
                .ToListAsync(ct);

            foreach (var id in ids)
            {
                _logger.LogInformation("Resuming incomplete verify job {JobId} from previous lifecycle", id);
                await _channel.Channel.Writer.WriteAsync(id, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to resume incomplete verify jobs");
        }
    }
}
