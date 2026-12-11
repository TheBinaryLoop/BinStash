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

using System.Text;

namespace BinStash.Core.Compression;

public sealed class TarWriter : IDisposable, IAsyncDisposable
{
    private static readonly byte[] ZeroBlock512 = new byte[512];
    private static readonly byte[] ZeroBlock1024 = new byte[1024];
    private readonly Stream _baseStream;
    private bool _disposed;

    public TarWriter(Stream baseStream)
    {
        _baseStream = baseStream;
    }

    /// <param name="extendedAttributes">
    /// Optional POSIX pax attributes for the entry, written as a pax extended header in front of
    /// it. Extractors apply the standard keys and ignore vendor keys such as <c>BINSTASH.*</c>.
    /// </param>
    public async Task WriteFileAsync(string name, byte[] data, DateTime? lastModifiedUtc = null, IReadOnlyDictionary<string, string>? extendedAttributes = null)
    {
        await WriteExtendedAttributesAsync(WithUnicodePath(name, extendedAttributes), lastModifiedUtc);
        var header = CreateTarHeader(name, data.Length, lastModifiedUtc ?? DateTime.UtcNow);
        await _baseStream.WriteAsync(header);
        await _baseStream.WriteAsync(data);

        await WritePaddingAsync(data.Length);
    }
    
    /// <inheritdoc cref="WriteFileAsync(string, byte[], DateTime?, IReadOnlyDictionary{string, string}?)"/>
    public async Task WriteFileAsync(string name, Func<Stream, Task> writeCallback, long length, DateTime? lastModifiedUtc = null, IReadOnlyDictionary<string, string>? extendedAttributes = null)
    {
        await WriteExtendedAttributesAsync(WithUnicodePath(name, extendedAttributes), lastModifiedUtc);
        var header = CreateTarHeader(name, length, lastModifiedUtc ?? DateTime.UtcNow);
        await _baseStream.WriteAsync(header);

        // The header has already promised `length` bytes. Writing any other amount would shift
        // every later entry off its 512-byte boundary and corrupt the rest of the archive — or,
        // worse, produce one that parses but holds the wrong bytes — so it is an error, not a
        // padding question.
        var counter = new CountingWriteStream(_baseStream);
        await writeCallback(counter);
        if (counter.BytesWritten != length)
        {
            throw new InvalidDataException(
                $"Tar entry '{name}' declared {length} bytes but {counter.BytesWritten} were written.");
        }

        await WritePaddingAsync(length);
    }

    /// <summary>Forwards writes to the archive stream and counts them. Write-only.</summary>
    private sealed class CountingWriteStream(Stream inner) : Stream
    {
        public long BytesWritten { get; private set; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            BytesWritten += count;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            inner.Write(buffer);
            BytesWritten += buffer.Length;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            BytesWritten += buffer.Length;
        }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>
    /// The ustar header stores names as ASCII, which turns every other character into '?', and
    /// holds at most a 100-byte name plus a 155-byte directory prefix split at a slash. When a name
    /// does not fit that, the real name travels as the standard pax <c>path</c> attribute, which
    /// extractors (System.Formats.Tar, bsdtar, GNU tar) apply in place of the header name, and the
    /// header holds an ASCII stand-in. So does any name over 100 bytes of an entry that gets a pax
    /// header anyway (see remarks); its header keeps the prefix split for tools that ignore pax.
    /// A name that fits, on an entry without attributes, is written exactly as before.
    /// </summary>
    /// <remarks>
    /// The prefix split alone is not enough once a pax header is present: System.Formats.Tar then
    /// ignores the ustar prefix — and every release file has one, for its content hash — so a long
    /// name that was only split came out as its last segments ("dir/sub/a.txt" as "a.txt"), and
    /// files from different directories landed on top of each other.
    /// </remarks>
    private static IReadOnlyDictionary<string, string>? WithUnicodePath(string name, IReadOnlyDictionary<string, string>? attributes)
    {
        var hasPaxHeader = attributes is { Count: > 0 };
        if (System.Text.Ascii.IsValid(name)
            && (name.Length <= 100 || (!hasPaxHeader && TrySplitUstarName(name, out _, out _))))
            return attributes;

        var withPath = attributes is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(attributes, StringComparer.Ordinal);
        withPath["path"] = name.Replace('\\', '/');
        return withPath;
    }

    /// <summary>
    /// Writes a pax extended header (typeflag <c>x</c>) carrying <paramref name="attributes"/>;
    /// it applies to the entry written next. Nothing is written for no attributes.
    /// </summary>
    private async Task WriteExtendedAttributesAsync(IReadOnlyDictionary<string, string>? attributes, DateTime? lastModifiedUtc)
    {
        if (attributes is null || attributes.Count == 0)
            return;

        var records = new MemoryStream();
        foreach (var (key, value) in attributes)
        {
            if (key.Length == 0 || key.Contains('=') || key.Contains('\n'))
                throw new ArgumentException($"Invalid pax attribute name '{key}'.", nameof(attributes));

            // "<length> <key>=<value>\n", where <length> counts the whole record including itself.
            var body = Encoding.UTF8.GetByteCount($" {key}={value}\n");
            var length = body + body.ToString(System.Globalization.CultureInfo.InvariantCulture).Length;
            if (length.ToString(System.Globalization.CultureInfo.InvariantCulture).Length != (length - body))
                length++;

            var record = Encoding.UTF8.GetBytes($"{length.ToString(System.Globalization.CultureInfo.InvariantCulture)} {key}={value}\n");
            records.Write(record);
        }

        var data = records.ToArray();
        var header = CreateTarHeader("PaxHeader", data.Length, lastModifiedUtc ?? DateTime.UtcNow, typeFlag: (byte)'x');
        await _baseStream.WriteAsync(header);
        await _baseStream.WriteAsync(data);
        await WritePaddingAsync(data.Length);
    }

    private async Task WritePaddingAsync(long length)
    {
        var padding = 512 - (length % 512);
        if (padding != 512)
            await _baseStream.WriteAsync(ZeroBlock512.AsMemory(0, (int)padding));
    }

    private static byte[] CreateTarHeader(string fullName, long size, DateTime lastModifiedUtc, byte typeFlag = (byte)'0')
    {
        var buffer = new byte[512];

        void WriteOctal(long value, int offset, int length)
        {
            var str = Convert.ToString(value, 8).PadLeft(length - 1, '0') + '\0';
            Encoding.ASCII.GetBytes(str).CopyTo(buffer, offset);
        }

        void WriteString(string value, int offset, int length)
        {
            var bytes = Encoding.ASCII.GetBytes(value);
            Array.Clear(buffer, offset, length);
            Array.Copy(bytes, 0, buffer, offset, Math.Min(bytes.Length, length));
        }

        // Split into name and prefix if needed. A name that cannot be split has already been
        // written as a pax path attribute (WithUnicodePath); the header gets a stand-in.
        if (!TrySplitUstarName(fullName, out var name, out var prefix))
            (name, prefix) = UstarStandIn(fullName);

        WriteString(name, 0, 100);
        WriteOctal(0, 100, 8); // mode
        WriteOctal(0, 108, 8); // uid
        WriteOctal(0, 116, 8); // gid
        WriteOctal(size, 124, 12);
        WriteOctal((long)(lastModifiedUtc - new DateTime(1970, 1, 1)).TotalSeconds, 136, 12);

        for (int i = 148; i < 156; i++) buffer[i] = (byte)' ';
        buffer[156] = typeFlag; // '0' = normal file, 'x' = pax extended header

        WriteString("ustar", 257, 6); // magic
        WriteString("00", 263, 2);    // version
        WriteString("binstash", 265, 32); // uname (optional)
        WriteString("binstash", 297, 32); // gname (optional)

        if (prefix != null)
            WriteString(prefix, 345, 155);

        var checksum = buffer.Sum(b => (int)b);
        WriteOctal(checksum, 148, 8);

        return buffer;
    }

    /// <summary>
    /// Splits <paramref name="fullName"/> into the ustar name (at most 100 bytes) and prefix (at
    /// most 155 bytes, cut at a slash); <c>false</c> if it cannot be.
    /// </summary>
    private static bool TrySplitUstarName(string fullName, out string name, out string? prefix)
    {
        name = fullName;
        prefix = null;

        if (Encoding.ASCII.GetByteCount(fullName) <= 100)
            return true;

        var parts = fullName.Replace('\\', '/').Split('/');
        for (var i = parts.Length - 1; i > 0; i--)
        {
            var candidateName = string.Join('/', parts.Skip(i));
            var candidatePrefix = string.Join('/', parts.Take(i));

            if (Encoding.ASCII.GetByteCount(candidateName) <= 100 &&
                Encoding.ASCII.GetByteCount(candidatePrefix) <= 155)
            {
                name = candidateName;
                prefix = candidatePrefix;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The header name for an entry whose real name travels as a pax <c>path</c>: the start of the
    /// directory and the end of the file name (which keeps its extension), truncated to fit. Only
    /// a tool that ignores pax headers ever sees it.
    /// </summary>
    private static (string Name, string? Prefix) UstarStandIn(string fullName)
    {
        var normalized = fullName.Replace('\\', '/');
        var slash = normalized.LastIndexOf('/');
        var fileName = slash < 0 ? normalized : normalized[(slash + 1)..];
        var directory = slash < 0 ? null : normalized[..slash];

        // Encoding.ASCII turns each non-ASCII char into one '?', so char counts are byte counts.
        var name = fileName.Length <= 100 ? fileName : fileName[^100..];
        var prefix = directory is null ? null : directory.Length <= 155 ? directory : directory[..155];
        return (name, prefix);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _baseStream.Write(ZeroBlock1024); // 2 empty 512-byte blocks
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _baseStream.WriteAsync(ZeroBlock1024);
    }
}
