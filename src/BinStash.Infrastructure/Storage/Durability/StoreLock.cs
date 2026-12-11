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

using System.Diagnostics;
using System.Globalization;

namespace BinStash.Infrastructure.Storage.Durability;

/// <summary>
/// Raised when a chunk store root is already locked by another process (or another store
/// instance in this process). Carries the lock path and, when known, who holds it.
/// </summary>
public sealed class StoreLockedException : IOException
{
    public StoreLockedException(string storeRoot, string lockPath, string? holder, Exception? inner)
        : base(BuildMessage(storeRoot, lockPath, holder, inner), inner)
    {
        StoreRoot = storeRoot;
        LockPath = lockPath;
        Holder = holder;
    }

    public string StoreRoot { get; }
    public string LockPath { get; }

    /// <summary>The holder's self-description from the owner file, if it could be read. Informational only.</summary>
    public string? Holder { get; }

    private static string BuildMessage(string storeRoot, string lockPath, string? holder, Exception? inner)
        => $"Chunk store '{storeRoot}' is already in use: the exclusive lock '{lockPath}' is held " +
           $"by {(string.IsNullOrWhiteSpace(holder) ? "another process (holder unknown)" : holder)}. " +
           "Only one BinStash server (or maintenance tool) may open a chunk store at a time. " +
           "Stop the other instance, or point this one at a different storage path." +
           (inner is null ? "" : $" ({inner.Message})");
}

/// <summary>
/// Exclusive, process-lifetime lock on a chunk store root, so that two servers (a blue/green
/// overlap, a second container, a maintenance tool) can never write — or garbage-collect — the
/// same store at once.
/// </summary>
/// <remarks>
/// <para>
/// The lock is an OS lock on an open file, not the file's existence. The file
/// (<see cref="FileName"/>) is created once and then left in place forever: a lock file left
/// behind by a crashed process does not block anyone, because the OS drops the lock with the
/// process. It is never deleted or replaced — unlinking it while held would let a second
/// process create a new file under the same name and lock that, and both would believe they
/// hold "the" lock.
/// </para>
/// <para>How exclusivity is obtained per platform:</para>
/// <list type="bullet">
///   <item><b>Windows:</b> the file is opened with <see cref="FileShare.None"/>; any further open
///         — from this or another process — fails with a sharing violation.</item>
///   <item><b>Linux/macOS:</b> share modes do not exist. The runtime translates
///         <see cref="FileShare.None"/> into <c>flock(LOCK_EX | LOCK_NB)</c>, and this class
///         additionally takes the same <c>flock</c> itself so the lock survives the runtime's
///         locking being switched off (<c>DOTNET_SYSTEM_IO_DISABLEFILELOCKING</c>). <c>flock</c>
///         locks belong to the open file description, so a second open even inside the same
///         process conflicts. They are advisory: they exclude other lockers (every BinStash
///         process), not arbitrary readers. Over NFS/SMB they are not reliable, which is one
///         more reason the store must live on a local volume.</item>
/// </list>
/// <para>
/// Who holds the lock is written, for operators only, to <see cref="OwnerFileName"/> next to
/// it. That file is a plain file a contender can read (the lock file itself is unreadable to
/// others while held on Linux), and it is never consulted to decide anything.
/// </para>
/// </remarks>
public sealed class StoreLock : IDisposable
{
    /// <summary>Name of the lock file in the store root.</summary>
    public const string FileName = ".binstash.lock";

    /// <summary>Name of the informational holder file in the store root.</summary>
    public const string OwnerFileName = ".binstash.lock.owner";

    private FileStream? _stream;

    private StoreLock(string storeRoot, string lockPath, FileStream stream)
    {
        StoreRoot = storeRoot;
        LockPath = lockPath;
        _stream = stream;
    }

    public string StoreRoot { get; }
    public string LockPath { get; }

    /// <summary>Takes the lock on <paramref name="storeRoot"/>, or fails immediately.</summary>
    /// <exception cref="StoreLockedException">The store is locked by someone else.</exception>
    public static StoreLock Acquire(string storeRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(storeRoot);

        var root = Path.GetFullPath(storeRoot);
        Directory.CreateDirectory(root);

        var lockPath = Path.Combine(root, FileName);
        var ownerPath = Path.Combine(root, OwnerFileName);

        FileStream stream;
        try
        {
            stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1);
        }
        catch (IOException ex) when (ex is not FileNotFoundException and not DirectoryNotFoundException and not PathTooLongException)
        {
            throw new StoreLockedException(root, lockPath, TryReadOwner(ownerPath), ex);
        }

        try
        {
            if (!NativeFileSystem.TryLockExclusive(stream.SafeFileHandle))
                throw new StoreLockedException(root, lockPath, TryReadOwner(ownerPath), inner: null);
        }
        catch
        {
            stream.Dispose();
            throw;
        }

        TryWriteOwner(ownerPath);
        return new StoreLock(root, lockPath, stream);
    }

    /// <summary>Releases the lock. The lock file stays where it is (see the class remarks).</summary>
    public void Dispose()
    {
        // Closing the handle is what releases both the share-mode lock and the flock.
        Interlocked.Exchange(ref _stream, null)?.Dispose();
    }

    private static string? TryReadOwner(string ownerPath)
    {
        try
        {
            var text = File.ReadAllText(ownerPath).Trim();
            return text.Length == 0 ? null : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void TryWriteOwner(string ownerPath)
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            var started = process.StartTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            File.WriteAllText(ownerPath,
                $"pid {Environment.ProcessId} ({process.ProcessName}) on host '{Environment.MachineName}', " +
                $"started {started}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                       or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            // Informational only; failing to describe the holder must not fail the lock.
        }
    }
}
