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

using BinStash.Infrastructure.Storage;
using BinStash.Infrastructure.Storage.Durability;
using FluentAssertions;

namespace BinStash.Server.Tests.Storage;

/// <summary>
/// One process per chunk store (audit finding F16). The OS lock is per open file, so a second
/// acquisition inside this same process conflicts exactly as one from another process would —
/// on Windows through the share mode, on Linux through <c>flock</c> on a separate open file
/// description — which is what lets these run in-process.
/// </summary>
public sealed class StoreLockTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "binstash-lock-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* temp dir */ }
    }

    [Fact]
    public void A_second_acquire_of_the_same_store_fails_and_names_the_path_and_holder()
    {
        using var first = StoreLock.Acquire(_root);

        var act = () => StoreLock.Acquire(_root);

        var thrown = act.Should().Throw<StoreLockedException>().Which;
        thrown.LockPath.Should().Be(Path.Combine(Path.GetFullPath(_root), StoreLock.FileName));
        thrown.Message.Should().Contain(thrown.LockPath);
        thrown.Holder.Should().Contain($"pid {Environment.ProcessId}").And.Contain(Environment.MachineName);
    }

    [Fact]
    public void Releasing_the_lock_lets_the_next_acquire_succeed_and_keeps_the_file()
    {
        StoreLock.Acquire(_root).Dispose();

        using var again = StoreLock.Acquire(_root);

        File.Exists(again.LockPath).Should().BeTrue(
            "the lock file is never deleted: unlinking it would let a second process lock a fresh file of the same name");
    }

    [Fact]
    public void A_lock_file_left_by_a_crashed_process_does_not_block()
    {
        // What a killed process leaves behind: the files, but no OS lock.
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, StoreLock.FileName), "");
        File.WriteAllText(Path.Combine(_root, StoreLock.OwnerFileName), "pid 1 on host 'gone'");

        using var acquired = StoreLock.Acquire(_root);

        File.ReadAllText(Path.Combine(_root, StoreLock.OwnerFileName)).Should().Contain($"pid {Environment.ProcessId}");
    }

    [Fact]
    public async Task A_second_object_store_on_the_same_root_refuses_to_open_until_the_first_is_disposed()
    {
        var first = new ObjectStore(_root, maxOpenHandlers: 4);

        var act = () => new ObjectStore(_root, maxOpenHandlers: 4);
        act.Should().Throw<StoreLockedException>();

        await first.DisposeAsync();

        await using var second = new ObjectStore(_root, maxOpenHandlers: 4);
        second.BasePath.Should().Be(_root);
    }

    [Fact]
    public async Task The_process_wide_cache_opens_one_store_per_directory_however_it_is_spelled()
    {
        var a = ObjectStoreManager.GetOrCreateChunkStorage(_root);
        try
        {
            var b = ObjectStoreManager.GetOrCreateChunkStorage(_root + Path.DirectorySeparatorChar);
            b.Should().BeSameAs(a);
        }
        finally
        {
            await a.DisposeAsync();
        }

        // A disposed store is evicted, so the next caller gets a fresh one holding the lock.
        var c = ObjectStoreManager.GetOrCreateChunkStorage(_root);
        try
        {
            c.Should().NotBeSameAs(a);
            var act = () => StoreLock.Acquire(_root);
            act.Should().Throw<StoreLockedException>();
        }
        finally
        {
            await c.DisposeAsync();
        }
    }
}
