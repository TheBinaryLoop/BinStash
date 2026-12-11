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

using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace BinStash.Infrastructure.Storage.Durability;

/// <summary>
/// The few file-system calls .NET does not expose and durability depends on: fsync of a
/// directory, a rename that is flushed before it returns, and an advisory lock that does not
/// depend on the runtime's own (switchable) locking.
/// </summary>
internal static partial class NativeFileSystem
{
    // ---- POSIX (Linux; macOS uses the same names) ----------------------------------------

    private const int ORdOnly = 0;
    private const int LockEx = 2;
    private const int LockNb = 4;

    // "libc" is special-cased by the runtime on Linux to the real C library (libc.so.6 on
    // glibc), so this does not depend on the libc.so development symlink being present.
    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int PosixOpen(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int PosixFsync(int fd);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int PosixClose(int fd);

    [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static partial int PosixFlock(int fd, int operation);

    // ---- Windows ---------------------------------------------------------------------------

    private const uint MoveFileReplaceExisting = 0x1;
    private const uint MoveFileWriteThrough = 0x8;

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WinMoveFileEx(string existingFileName, string newFileName, uint flags);

    /// <summary>
    /// Makes the directory entries of <paramref name="directory"/> durable: the creation,
    /// rename or removal of a file inside it survives a power loss once this returns.
    /// </summary>
    /// <remarks>
    /// <para>
    /// On Linux this is <c>open(dir, O_RDONLY)</c> + <c>fsync</c>, the documented way to persist a
    /// rename (ext4 and xfs do not guarantee it otherwise). A failure is raised, never swallowed:
    /// a caller that is about to commit a database row naming the file must not proceed on an
    /// unknown outcome.
    /// </para>
    /// <para>
    /// Windows has no supported equivalent — <c>FlushFileBuffers</c> on a directory handle is not
    /// a documented durability primitive. NTFS journals its metadata, and the rename itself is
    /// issued with <c>MOVEFILE_WRITE_THROUGH</c> (see <see cref="MoveReplace"/>), which is the
    /// strongest guarantee the platform offers, so this is a no-op there.
    /// </para>
    /// </remarks>
    public static void FlushDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
            return;

        var fd = PosixOpen(directory, ORdOnly);
        if (fd < 0)
            throw new IOException($"Could not open directory '{directory}' to flush it.", new Win32Exception(Marshal.GetLastPInvokeError()));

        try
        {
            if (PosixFsync(fd) != 0)
                throw new IOException($"fsync of directory '{directory}' failed.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }
        finally
        {
            _ = PosixClose(fd);
        }
    }

    private const int ErrorAccessDenied = 5;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;

    /// <summary>
    /// How long <see cref="MoveReplace"/> keeps retrying a rename that another process blocks by
    /// holding the destination (or source) open. Long enough for antivirus or the search indexer
    /// to finish a scan, short enough that a real permission problem is reported promptly.
    /// </summary>
    internal static readonly TimeSpan MoveRetryBudget = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan MoveRetryMaxDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Atomically renames <paramref name="source"/> onto <paramref name="destination"/>,
    /// replacing it if it exists. On Windows the rename is issued write-through, so it is on
    /// disk when this returns; elsewhere it is <c>rename(2)</c> and the caller must flush the
    /// directory with <see cref="FlushDirectory"/>.
    /// </summary>
    /// <remarks>
    /// On Windows a rename onto a file fails with access denied or a sharing violation while any
    /// other process has it open without <c>FILE_SHARE_DELETE</c> — antivirus and the search
    /// indexer do so briefly after every write. Those errors are retried with backoff for up to
    /// <see cref="MoveRetryBudget"/>, each time with the same single write-through
    /// <c>MoveFileEx</c>, so the replace stays atomic: the destination holds its old content or
    /// the new one, never neither. A destination that is a directory is not retried; that access
    /// denied is permanent.
    /// </remarks>
    /// <returns>How many retries the rename needed (0 when the first attempt succeeded).</returns>
    public static int MoveReplace(string source, string destination)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.Move(source, destination, overwrite: true);
            return 0;
        }

        var started = Environment.TickCount64;
        for (var retries = 0; ; retries++)
        {
            if (TryMoveReplaceWindows(source, destination, retries, started, out var delay))
                return retries;

            Thread.Sleep(delay);
        }
    }

    /// <summary>
    /// <see cref="MoveReplace"/> that waits between retries without blocking a thread. The rename
    /// itself is the same.
    /// </summary>
    public static async Task<int> MoveReplaceAsync(string source, string destination, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.Move(source, destination, overwrite: true);
            return 0;
        }

        var started = Environment.TickCount64;
        for (var retries = 0; ; retries++)
        {
            if (TryMoveReplaceWindows(source, destination, retries, started, out var delay))
                return retries;

            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// One write-through <c>MoveFileEx</c>. True when it succeeded; false with the time to wait
    /// when it failed in a way worth retrying and the budget allows; throws otherwise.
    /// </summary>
    private static bool TryMoveReplaceWindows(string source, string destination, int retries, long startedTicks, out TimeSpan delay)
    {
        delay = TimeSpan.Zero;
        if (WinMoveFileEx(source, destination, MoveFileReplaceExisting | MoveFileWriteThrough))
        {
            if (retries > 0)
            {
                StoreDiagnostics.CreateLogger(typeof(NativeFileSystem).FullName!).LogWarning(
                    "Replacing {Destination} needed {Retries} retries over {ElapsedMs} ms: another process held the file open (antivirus or indexer)",
                    destination, retries, Environment.TickCount64 - startedTicks);
            }
            return true;
        }

        var error = Marshal.GetLastPInvokeError();
        var elapsed = TimeSpan.FromMilliseconds(Environment.TickCount64 - startedTicks);
        var transient = error is ErrorAccessDenied or ErrorSharingViolation or ErrorLockViolation
                        && !Directory.Exists(destination);

        if (transient && elapsed < MoveRetryBudget)
        {
            // 10, 20, 40 … ms, capped, and never past the budget.
            var backoff = TimeSpan.FromMilliseconds(Math.Min(10 * Math.Pow(2, retries), MoveRetryMaxDelay.TotalMilliseconds));
            var left = MoveRetryBudget - elapsed;
            delay = backoff < left ? backoff : left;
            return false;
        }

        var message = $"Could not move '{source}' to '{destination}': {new Win32Exception(error).Message}";
        if (retries > 0)
            message += $" (still failing after {retries} retries over {elapsed.TotalMilliseconds:0} ms)";

        throw new IOException(message, error | unchecked((int)0x80070000));
    }

    /// <summary>
    /// Takes an exclusive, non-blocking <c>flock</c> on an already-open file. Used on top of the
    /// runtime's own <see cref="FileShare.None"/> lock so that exclusivity does not silently
    /// disappear when the runtime's locking is switched off
    /// (<c>DOTNET_SYSTEM_IO_DISABLEFILELOCKING</c>). Returns false when another open file
    /// description holds the lock. No-op (true) on Windows, where the share mode is the lock.
    /// </summary>
    public static bool TryLockExclusive(SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows())
            return true;

        var added = false;
        handle.DangerousAddRef(ref added);
        try
        {
            var fd = (int)handle.DangerousGetHandle();
            if (PosixFlock(fd, LockEx | LockNb) == 0)
                return true;

            var errno = Marshal.GetLastPInvokeError();
            // EWOULDBLOCK (11 on Linux, 35 on macOS) is the only answer that means "held".
            // Anything else (ENOLCK, EINVAL on a file system without flock) means the lock
            // cannot be taken at all, which is not the same as being free; surface it.
            if (errno is 11 or 35)
                return false;

            throw new IOException("flock failed on the store lock file.", new Win32Exception(errno));
        }
        finally
        {
            if (added)
                handle.DangerousRelease();
        }
    }
}
