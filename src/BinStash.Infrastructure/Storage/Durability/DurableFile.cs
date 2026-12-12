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

namespace BinStash.Infrastructure.Storage.Durability;

/// <summary>
/// Crash-safe whole-file writes: once <see cref="WriteAsync"/> returns, the file exists at its
/// final path with exactly the given bytes and survives a power loss; if the process dies
/// earlier, the final path holds either its previous content or nothing, never a torn file.
/// </summary>
/// <remarks>
/// <para>The sequence is the standard one, in this order:</para>
/// <list type="number">
///   <item>write to a uniquely named temp file in the same directory (same file system, so the
///         rename below is atomic);</item>
///   <item>fsync the temp file (<c>Flush(flushToDisk: true)</c>, as the pack writer does);</item>
///   <item>rename it onto the final name, replacing any existing file — write-through on
///         Windows, where a rename blocked for a moment by another process holding the file
///         open (antivirus, indexer) is retried briefly (<see cref="NativeFileSystem.MoveReplace"/>);</item>
///   <item>fsync the directory (Linux), and the parent of every directory this call created,
///         so the new directory entries are durable too.</item>
/// </list>
/// <para>
/// A caller that records the file somewhere else — a database row naming it — must only do so
/// after this returns. Temp files left by a crash between steps 1 and 3 carry
/// <see cref="TempSuffix"/> and are removed by <see cref="DeleteOrphanTempFiles"/>, which a
/// caller may only run while it is the sole writer (the store lock is held).
/// </para>
/// </remarks>
internal static class DurableFile
{
    /// <summary>
    /// Suffix of in-flight temp files. Deliberately not a suffix any stored object uses, so a
    /// half-written file never matches an enumeration of real ones (<c>*.rdef</c>).
    /// </summary>
    public const string TempSuffix = ".bstmp";

    public static async Task WriteAsync(string finalPath, ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(finalPath))
                        ?? throw new ArgumentException($"Cannot determine the directory of '{finalPath}'.", nameof(finalPath));

        var created = EnsureDirectory(directory);

        var tempPath = $"{finalPath}.{Guid.NewGuid():N}{TempSuffix}";
        try
        {
            await using (var fs = new FileStream(
                             tempPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             bufferSize: 64 * 1024,
                             FileOptions.Asynchronous))
            {
                await fs.WriteAsync(data, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }

            await NativeFileSystem.MoveReplaceAsync(tempPath, finalPath, ct).ConfigureAwait(false);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }

        NativeFileSystem.FlushDirectory(directory);

        // A directory this call created is itself a new entry in its parent; without flushing
        // the parent, a power loss can drop the whole directory and the file with it.
        foreach (var dir in created)
        {
            var parent = Path.GetDirectoryName(dir);
            if (parent is not null)
                NativeFileSystem.FlushDirectory(parent);
        }
    }

    /// <summary>
    /// Atomically replaces <paramref name="destination"/> with <paramref name="source"/>, a file
    /// the caller has already written and flushed to disk in the same directory, and makes the
    /// rename durable (steps 3 and 4 of <see cref="WriteAsync"/>). For files too large to build
    /// in memory, such as a rewritten pack.
    /// </summary>
    public static void Replace(string source, string destination)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(destination))
                        ?? throw new ArgumentException($"Cannot determine the directory of '{destination}'.", nameof(destination));

        NativeFileSystem.MoveReplace(source, destination);
        NativeFileSystem.FlushDirectory(directory);
    }

    /// <summary>
    /// Empties <paramref name="path"/> (creating it if <paramref name="createIfMissing"/>) and
    /// flushes the new length to disk before returning.
    /// </summary>
    public static void Truncate(string path, bool createIfMissing)
    {
        if (!createIfMissing && !File.Exists(path))
            return;

        using var fs = new FileStream(path, createIfMissing ? FileMode.Create : FileMode.Truncate, FileAccess.Write, FileShare.Read | FileShare.Delete);
        fs.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Deletes temp files a crashed <see cref="WriteAsync"/> left under <paramref name="root"/>.
    /// Only safe while no other writer can be mid-write in that tree, i.e. while the store lock
    /// is held; a live writer's temp file would otherwise be deleted under it.
    /// </summary>
    /// <returns>The number of files removed.</returns>
    public static int DeleteOrphanTempFiles(string root)
    {
        if (!Directory.Exists(root))
            return 0;

        var removed = 0;
        foreach (var path in Directory.EnumerateFiles(root, "*" + TempSuffix, SearchOption.AllDirectories))
        {
            if (!path.EndsWith(TempSuffix, StringComparison.Ordinal))
                continue;

            if (TryDelete(path))
                removed++;
        }

        return removed;
    }

    /// <summary>Creates <paramref name="directory"/> and returns the directories that did not exist yet, outermost first.</summary>
    private static List<string> EnsureDirectory(string directory)
    {
        var missing = new List<string>();
        for (var dir = directory; dir is not null && !Directory.Exists(dir); dir = Path.GetDirectoryName(dir))
            missing.Add(dir);

        if (missing.Count == 0)
            return missing;

        Directory.CreateDirectory(directory);
        missing.Reverse();
        return missing;
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
