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

namespace BinStash.Server.Helpers;

/// <summary>
/// A write-only pass-through that can be switched off: after <see cref="Discard"/> every write
/// and flush is dropped instead of reaching the inner stream.
/// </summary>
/// <remarks>
/// A streamed archive is wrapped in writers (tar, zstd) whose disposal completes the format — the
/// tar end-of-archive blocks, the zstd frame epilogue. When serving fails halfway through, letting
/// those disposals run against the response would turn a truncated download into a well-formed
/// archive that is merely missing its tail, which a client can mistake for success. Discarding
/// first means the client only ever sees the bytes written before the failure, followed by an
/// aborted connection.
/// </remarks>
internal sealed class DiscardableWriteStream(Stream inner) : Stream
{
    /// <summary>True once <see cref="Discard"/> has been called.</summary>
    public bool IsDiscarding { get; private set; }

    /// <summary>Stops forwarding. Irreversible.</summary>
    public void Discard() => IsDiscarding = true;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Flush()
    {
        if (!IsDiscarding) inner.Flush();
    }

    public override Task FlushAsync(CancellationToken cancellationToken)
        => IsDiscarding ? Task.CompletedTask : inner.FlushAsync(cancellationToken);

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (!IsDiscarding) inner.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (!IsDiscarding) inner.Write(buffer);
    }

    public override void WriteByte(byte value)
    {
        if (!IsDiscarding) inner.WriteByte(value);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => IsDiscarding ? Task.CompletedTask : inner.WriteAsync(buffer, offset, count, cancellationToken);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        => IsDiscarding ? ValueTask.CompletedTask : inner.WriteAsync(buffer, cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }
}
