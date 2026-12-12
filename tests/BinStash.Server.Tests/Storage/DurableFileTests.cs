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

using BinStash.Infrastructure.Storage.Durability;
using FluentAssertions;

namespace BinStash.Server.Tests.Storage;

public sealed class DurableFileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "binstash-durable-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* temp dir */ }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string[] AllFiles() => Directory.GetFiles(_root, "*", SearchOption.AllDirectories);

    [Fact]
    public async Task Writes_the_bytes_into_missing_directories_and_leaves_no_temp_file()
    {
        var target = Path.Combine(_root, "a", "b", "file.rdef");
        byte[] data = [1, 2, 3, 4, 5];

        await DurableFile.WriteAsync(target, data, Ct);

        (await File.ReadAllBytesAsync(target, Ct)).Should().Equal(data);
        AllFiles().Should().ContainSingle().Which.Should().Be(target);
    }

    [Fact]
    public async Task Replaces_an_existing_file_whole()
    {
        var target = Path.Combine(_root, "file.rdef");
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(target, new byte[4096], Ct);

        byte[] replacement = [9, 8, 7];
        await DurableFile.WriteAsync(target, replacement, Ct);

        (await File.ReadAllBytesAsync(target, Ct)).Should().Equal(replacement,
            "the old content is replaced as a whole, never overwritten in place");
        AllFiles().Should().ContainSingle();
    }

    [Fact]
    public async Task A_failed_replace_keeps_the_original_and_removes_its_temp_file()
    {
        // The final name is taken by a directory, so the rename step fails — after the temp file
        // has been fully written and flushed, which is the interesting point to fail at.
        var target = Path.Combine(_root, "file.rdef");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.txt"), "original");

        var act = () => DurableFile.WriteAsync(target, new byte[] { 1, 2, 3 }, Ct);

        await act.Should().ThrowAsync<Exception>();
        Directory.Exists(target).Should().BeTrue();
        File.ReadAllText(Path.Combine(target, "keep.txt")).Should().Be("original");
        Directory.GetFiles(_root, "*" + DurableFile.TempSuffix, SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public async Task A_cancelled_write_leaves_neither_the_final_file_nor_a_temp_file()
    {
        var target = Path.Combine(_root, "file.rdef");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => DurableFile.WriteAsync(target, new byte[1024], cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        File.Exists(target).Should().BeFalse();
        AllFiles().Should().BeEmpty();
    }

    [Fact]
    public void Orphan_cleanup_removes_only_temp_files()
    {
        var dir = Path.Combine(_root, "Releases", "abc");
        Directory.CreateDirectory(dir);
        var keep = Path.Combine(dir, "abc123.rdef");
        var orphan = keep + ".0123456789abcdef" + DurableFile.TempSuffix;
        var unrelated = Path.Combine(dir, "notes.tmp");
        File.WriteAllText(keep, "x");
        File.WriteAllText(orphan, "x");
        File.WriteAllText(unrelated, "x");

        DurableFile.DeleteOrphanTempFiles(Path.Combine(_root, "Releases")).Should().Be(1);

        File.Exists(keep).Should().BeTrue();
        File.Exists(unrelated).Should().BeTrue();
        File.Exists(orphan).Should().BeFalse();
    }

    [Fact]
    public async Task Replace_waits_out_a_target_briefly_held_open_by_another_process()
    {
        // What antivirus or the search indexer does on Windows: open the file for a moment
        // without FILE_SHARE_DELETE, which makes a rename onto it fail with access denied.
        Directory.CreateDirectory(_root);
        var target = Path.Combine(_root, "file.rdef");
        var source = Path.Combine(_root, "file.rdef.new" + DurableFile.TempSuffix);
        await File.WriteAllBytesAsync(target, [1, 1, 1], Ct);
        await File.WriteAllBytesAsync(source, [2, 2, 2], Ct);

        using var held = new ManualResetEventSlim();
        var holder = Task.Run(() =>
        {
            using var fs = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
            held.Set();
            Thread.Sleep(200);
        }, Ct);
        held.Wait(Ct);

        var retries = NativeFileSystem.MoveReplace(source, target);
        await holder;

        (await File.ReadAllBytesAsync(target, Ct)).Should().Equal([2, 2, 2], "the rename went through once the handle was closed");
        File.Exists(source).Should().BeFalse();
        if (OperatingSystem.IsWindows())
            retries.Should().BeGreaterThan(0, "the target was held when the first rename was tried");
    }

    [Fact]
    public async Task DurableFile_Replace_succeeds_while_the_target_is_briefly_held()
    {
        Directory.CreateDirectory(_root);
        var target = Path.Combine(_root, "file.rdef");
        var source = Path.Combine(_root, "file.rdef.new" + DurableFile.TempSuffix);
        await File.WriteAllBytesAsync(target, [1, 1, 1], Ct);
        await File.WriteAllBytesAsync(source, [3, 3, 3], Ct);

        using var held = new ManualResetEventSlim();
        var holder = Task.Run(() =>
        {
            using var fs = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
            held.Set();
            Thread.Sleep(200);
        }, Ct);
        held.Wait(Ct);

        DurableFile.Replace(source, target);
        await holder;

        (await File.ReadAllBytesAsync(target, Ct)).Should().Equal([3, 3, 3]);
        AllFiles().Should().ContainSingle();
    }

    [Fact]
    public async Task A_target_held_longer_than_the_retry_budget_still_fails()
    {
        // Bounded: a real permission problem, or a handle that never closes, is reported rather
        // than waited on forever. The original is left as it was.
        Directory.CreateDirectory(_root);
        var target = Path.Combine(_root, "file.rdef");
        var source = Path.Combine(_root, "file.rdef.new" + DurableFile.TempSuffix);
        await File.WriteAllBytesAsync(target, [1, 1, 1], Ct);
        await File.WriteAllBytesAsync(source, [2, 2, 2], Ct);

        if (!OperatingSystem.IsWindows())
            return; // an open handle does not block a rename elsewhere

        using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            var act = () => NativeFileSystem.MoveReplace(source, target);

            act.Should().Throw<IOException>();
            started.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
        }

        (await File.ReadAllBytesAsync(target, Ct)).Should().Equal([1, 1, 1]);
        File.Exists(source).Should().BeTrue();
    }

    [Fact]
    public void Flushing_a_directory_succeeds_on_this_platform()
    {
        // On Linux this is a real open + fsync through libc; it must resolve and succeed, because
        // a failure here fails every release-definition write.
        Directory.CreateDirectory(_root);

        var act = () => NativeFileSystem.FlushDirectory(_root);

        act.Should().NotThrow();
    }
}
