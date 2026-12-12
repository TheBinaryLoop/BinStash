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

using BinStash.Contracts.Hashing;
using BinStash.Core.Entities;
using BinStash.Server.Services.ChunkStores;
using FluentAssertions;

namespace BinStash.Server.Tests.ChunkStores;

/// <summary>The ordering primitives garbage collection and ingest share (audit F07, F09).</summary>
public sealed class GcIngestCoordinatorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Hash32 H(byte b) => new(Enumerable.Repeat(b, 32).ToArray());

    [Fact]
    public async Task A_collector_section_waits_for_ingest_steps_in_flight_and_later_steps_wait_for_it()
    {
        var coordinator = new GcIngestCoordinator();
        var store = Guid.NewGuid();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.CollectorWaiting = _ => waiting.TrySetResult();

        var ingest = await coordinator.EnterIngestWriteAsync(store, Ct);
        var collector = coordinator.EnterCollectorSectionAsync(store, Ct);
        await waiting.Task;
        collector.IsCompleted.Should().BeFalse("an ingest step is in flight");

        var laterIngest = coordinator.EnterIngestWriteAsync(store, Ct);
        laterIngest.IsCompleted.Should().BeFalse("a waiting collector is not starved by new ingest");

        await ingest.DisposeAsync();
        var section = await collector;
        laterIngest.IsCompleted.Should().BeFalse("the collector holds the gate");

        await section.DisposeAsync();
        await (await laterIngest).DisposeAsync();

        // Another store is never affected.
        await (await coordinator.EnterCollectorSectionAsync(Guid.NewGuid(), Ct)).DisposeAsync();
    }

    [Fact]
    public async Task Ingest_steps_do_not_exclude_each_other()
    {
        var coordinator = new GcIngestCoordinator();
        var store = Guid.NewGuid();
        var a = await coordinator.EnterIngestWriteAsync(store, Ct);
        var b = await coordinator.EnterIngestWriteAsync(store, Ct);
        await a.DisposeAsync();
        await b.DisposeAsync();
    }

    [Fact]
    public async Task A_cancelled_collector_wait_releases_the_ingest_queued_behind_it()
    {
        var coordinator = new GcIngestCoordinator();
        var store = Guid.NewGuid();
        var ingest = await coordinator.EnterIngestWriteAsync(store, Ct);

        using var cts = new CancellationTokenSource();
        var collector = coordinator.EnterCollectorSectionAsync(store, cts.Token);
        var queued = coordinator.EnterIngestWriteAsync(store, Ct);
        queued.IsCompleted.Should().BeFalse();

        await cts.CancelAsync();
        await FluentActions.Awaiting(() => collector).Should().ThrowAsync<OperationCanceledException>();
        await (await queued).DisposeAsync();
        await ingest.DisposeAsync();
    }

    [Fact]
    public async Task Roots_registered_before_a_run_starts_are_copied_into_it_and_later_ones_added()
    {
        var coordinator = new GcIngestCoordinator();
        var store = Guid.NewGuid();

        var inFlight = coordinator.BeginFinalize(store);
        await inFlight.AddRootsAsync(GcObjectCategory.FileDefinition, [H(1)], Ct);
        await inFlight.AddReleasePackageAsync("ABCD", Ct);

        var done = coordinator.BeginFinalize(store);
        await done.AddRootsAsync(GcObjectCategory.Chunk, [H(9)], Ct);
        await done.DisposeAsync();

        var run = await coordinator.StartRunAsync(store, Ct);
        run.Contains(GcObjectCategory.FileDefinition, H(1)).Should().BeTrue("a finalize in flight when the run starts is copied in");
        run.ContainsReleasePackage("abcd").Should().BeTrue();
        run.Contains(GcObjectCategory.Chunk, H(9)).Should().BeFalse("a finalize that completed before the run committed its release, which marking reads");

        await inFlight.AddRootsAsync(GcObjectCategory.Chunk, [H(2)], Ct);
        run.Contains(GcObjectCategory.Chunk, H(2)).Should().BeTrue();
        run.Contains(GcObjectCategory.FileDefinition, H(2)).Should().BeFalse("categories are distinct");

        var act = () => coordinator.StartRunAsync(store, Ct);
        await act.Should().ThrowAsync<InvalidOperationException>("two runs never share a store");

        coordinator.EndRun(run);
        await inFlight.AddRootsAsync(GcObjectCategory.Chunk, [H(3)], Ct);
        run.Contains(GcObjectCategory.Chunk, H(3)).Should().BeFalse("an ended run collects nothing more");
        coordinator.EndRun(await coordinator.StartRunAsync(store, Ct));
    }
}
