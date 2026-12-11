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

using System.Formats.Tar;
using TarWriter = BinStash.Core.Compression.TarWriter;
using BinStash.Contracts.Hashing;
using BinStash.Core.Compression;
using BinStash.Core.Storage;
using FluentAssertions;
using ZstdNet;

namespace BinStash.Core.Tests.Compression;

/// <summary>
/// The client-side check of a downloaded release archive against the content hashes the server
/// ships in it, and the tar writer's refusal to frame an entry with the wrong number of bytes.
/// </summary>
public sealed class ReleaseArchiveVerificationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "binstash-archive-verification", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* temp dir */ }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Hash32 HashOf(byte[] data) => new(Blake3.Hasher.Hash(data).AsSpan());

    private static byte[] RandomBytes(int length)
    {
        var bytes = new byte[length];
        Random.Shared.NextBytes(bytes);
        return bytes;
    }

    /// <summary>An archive in the legacy layout older servers write: each file followed by a <c>.hash</c> entry.</summary>
    private static async Task<byte[]> ArchiveAsync(params (string Name, byte[] Content, Hash32? DeclaredHash)[] files)
    {
        using var ms = new MemoryStream();
        await using (var compressor = new CompressionStream(ms))
        await using (var tar = new TarWriter(compressor))
        {
            foreach (var (name, content, declared) in files)
            {
                await tar.WriteFileAsync(name, content);
                if (declared is { } hash)
                    await tar.WriteFileAsync($"{name}.hash", hash.GetBytes());
            }
        }

        return ms.ToArray();
    }

    /// <summary>An archive in the current format: pax hash attributes, plus marked legacy sidecars where they fit.</summary>
    private static async Task<byte[]> PaxArchiveAsync(params (string Name, byte[] Content, Hash32 DeclaredHash)[] files)
    {
        var paths = ReleaseArchiveFormat.NewPathSet(files.Select(f => f.Name));
        using var ms = new MemoryStream();
        await using (var compressor = new CompressionStream(ms))
        await using (var tar = new TarWriter(compressor))
        {
            foreach (var (name, content, declared) in files)
            {
                await tar.WriteFileAsync(name, content, extendedAttributes: ReleaseArchiveFormat.FileAttributes(declared));
                if (ReleaseArchiveFormat.CanWriteSidecar(name, paths))
                    await tar.WriteFileAsync(name + ".hash", declared.GetBytes(), extendedAttributes: ReleaseArchiveFormat.SidecarAttributes(name));
            }
        }

        return ms.ToArray();
    }

    [Fact]
    public async Task Pax_archive_verifies_every_file_and_skips_the_legacy_sidecars()
    {
        var a = RandomBytes(10_000);
        var b = RandomBytes(0);
        var archive = await PaxArchiveAsync(("comp/a.bin", a, HashOf(a)), ("comp/b.bin", b, HashOf(b)));

        var verified = await ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(archive), Ct);

        verified.Should().Equal(
            new VerifiedArchiveFile("comp/a.bin", a.Length, HashOf(a)),
            new VerifiedArchiveFile("comp/b.bin", 0, HashOf(b)));
    }

    [Fact]
    public async Task Pax_archive_file_not_matching_its_attribute_is_rejected()
    {
        var a = RandomBytes(1000);
        var archive = await PaxArchiveAsync(("comp/a.bin", a, HashOf(RandomBytes(1000))));

        var act = () => ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(archive), Ct);

        (await act.Should().ThrowAsync<ContentIntegrityException>()).Which.Message.Should().Contain("comp/a.bin");
    }

    /// <summary>
    /// A release holding both <c>x</c> and <c>x.hash</c>: the server must not write a sidecar for
    /// <c>x</c> on top of the real <c>x.hash</c>. Standard extraction (what any CLI does) must
    /// leave the release's own <c>x.hash</c> on disk, and both files must verify.
    /// </summary>
    [Fact]
    public async Task Release_file_named_like_a_sidecar_is_never_shadowed()
    {
        var x = RandomBytes(100);
        var realHashFile = RandomBytes(32);
        var archive = await PaxArchiveAsync(("comp/x", x, HashOf(x)), ("comp/x.hash", realHashFile, HashOf(realHashFile)));

        var names = new List<string>();
        await using (var decompressor = new DecompressionStream(new MemoryStream(archive)))
        await using (var reader = new TarReader(decompressor))
        {
            while (await reader.GetNextEntryAsync(cancellationToken: Ct) is { } entry)
                names.Add(entry.Name);
        }

        names.Should().Equal("comp/x", "comp/x.hash", "comp/x.hash.hash");

        var verified = await ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(archive), Ct);
        verified.Select(v => v.Name).Should().Equal("comp/x", "comp/x.hash");

        Directory.CreateDirectory(_root);
        await using (var decompressor = new DecompressionStream(new MemoryStream(archive)))
            await TarFile.ExtractToDirectoryAsync(decompressor, _root, true, Ct);

        (await File.ReadAllBytesAsync(Path.Combine(_root, "comp", "x.hash"), Ct)).Should().Equal(realHashFile);
        (await File.ReadAllBytesAsync(Path.Combine(_root, "comp", "x"), Ct)).Should().Equal(x);
        await ReleaseArchiveVerifier.VerifyExtractedFilesAsync(_root, verified, Ct);
    }

    /// <summary>
    /// The ustar header can only hold ASCII names; anything else travels as the pax <c>path</c>
    /// attribute, so it verifies and extracts under its real name.
    /// </summary>
    [Fact]
    public async Task Non_ascii_file_name_verifies_and_extracts_under_its_real_name()
    {
        var a = RandomBytes(500);
        const string name = "comp/Größe – Übersicht.bin";
        var archive = await PaxArchiveAsync((name, a, HashOf(a)));

        var verified = await ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(archive), Ct);
        verified.Should().ContainSingle().Which.Name.Should().Be(name);

        Directory.CreateDirectory(_root);
        await using (var decompressor = new DecompressionStream(new MemoryStream(archive)))
            await TarFile.ExtractToDirectoryAsync(decompressor, _root, true, Ct);

        (await File.ReadAllBytesAsync(Path.Combine(_root, "comp", "Größe – Übersicht.bin"), Ct)).Should().Equal(a);
        (await File.ReadAllBytesAsync(Path.Combine(_root, "comp", "Größe – Übersicht.bin.hash"), Ct)).Should().Equal(HashOf(a).GetBytes());
        await ReleaseArchiveVerifier.VerifyExtractedFilesAsync(_root, verified, Ct);
    }

    public static TheoryData<string> LongPaths => new()
    {
        // Over 255 characters in all: no ustar name/prefix split can hold it.
        string.Join('/', Enumerable.Range(0, 12).Select(i => $"directory-level-{i:00}-with-a-long-name")) + "/final-file-name.bin",
        // Under 255 in all, but the last segment alone is over 100 characters.
        "comp/" + new string('n', 140) + ".bin",
        // A single segment over 100 characters with no slash at all.
        new string('s', 180) + ".dat",
    };

    /// <summary>
    /// Paths the ustar header cannot hold travel as a pax <c>path</c>, like non-ASCII names, so
    /// any path a release can contain can be downloaded. Used to throw in the writer.
    /// </summary>
    [Theory]
    [MemberData(nameof(LongPaths))]
    public async Task Long_path_verifies_and_extracts_under_its_real_name(string name)
    {
        var a = RandomBytes(300);
        var archive = await PaxArchiveAsync((name, a, HashOf(a)));

        var verified = await ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(archive), Ct);
        verified.Should().ContainSingle().Which.Name.Should().Be(name);

        Directory.CreateDirectory(_root);
        await using (var decompressor = new DecompressionStream(new MemoryStream(archive)))
            await TarFile.ExtractToDirectoryAsync(decompressor, _root, true, Ct);

        (await File.ReadAllBytesAsync(Path.Combine(_root, name), Ct)).Should().Equal(a);
        (await File.ReadAllBytesAsync(Path.Combine(_root, name + ".hash"), Ct)).Should().Equal(HashOf(a).GetBytes());
        await ReleaseArchiveVerifier.VerifyExtractedFilesAsync(_root, verified, Ct);
    }

    [Fact]
    public async Task A_path_over_300_characters_round_trips_through_System_Formats_Tar()
    {
        var name = string.Join('/', Enumerable.Range(0, 20).Select(i => $"segment-{i:00}")) + "/" + new string('f', 120) + ".bin";
        name.Length.Should().BeGreaterThan(300);
        var a = RandomBytes(10);

        using var ms = new MemoryStream();
        await using (var tar = new TarWriter(ms))
            await tar.WriteFileAsync(name, a);

        ms.Position = 0;
        await using var reader = new System.Formats.Tar.TarReader(ms);
        var entry = await reader.GetNextEntryAsync(cancellationToken: Ct);
        entry.Should().NotBeNull();
        entry!.Name.Should().Be(name);
        entry.Length.Should().Be(a.Length);
        (await reader.GetNextEntryAsync(cancellationToken: Ct)).Should().BeNull();
    }

    /// <summary>A name the ustar header can hold is written exactly as before: no pax header.</summary>
    [Theory]
    [InlineData("comp/short.bin")]
    [InlineData("a-directory-name-that-is-long-enough/to-need-the-ustar-prefix-field/because-the-whole-path-is-over-one-hundred-chars.bin")]
    public async Task A_path_the_ustar_header_can_hold_gets_no_pax_header(string name)
    {
        using var ms = new MemoryStream();
        await using (var tar = new TarWriter(ms))
            await tar.WriteFileAsync(name, [1, 2, 3], new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        ms.Position = 0;
        await using var reader = new System.Formats.Tar.TarReader(ms);
        var entry = await reader.GetNextEntryAsync(cancellationToken: Ct);
        entry.Should().BeOfType<UstarTarEntry>();
        entry!.Name.Should().Be(name);
    }

    /// <summary>
    /// A name the ustar header can only hold split into prefix + name, on an entry that has a pax
    /// header anyway (every release file does, for its hash). System.Formats.Tar ignores the ustar
    /// prefix of such an entry, so without a pax <c>path</c> the name came back as its last segment.
    /// </summary>
    [Theory]
    [InlineData("x/dir_one_long_name_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/nested_level_two_bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb/same.txt")]
    [InlineData("a-directory-name-that-is-long-enough/to-need-the-ustar-prefix-field/because-the-whole-path-is-over-one-hundred-chars.bin")]
    public async Task A_split_name_behind_a_pax_header_reads_back_whole(string name)
    {
        name.Length.Should().BeInRange(101, 255);
        using var ms = new MemoryStream();
        await using (var tar = new TarWriter(ms))
            await tar.WriteFileAsync(name, [1, 2, 3], extendedAttributes: ReleaseArchiveFormat.FileAttributes(HashOf([1, 2, 3])));

        ms.Position = 0;
        await using var reader = new System.Formats.Tar.TarReader(ms);
        var entry = await reader.GetNextEntryAsync(cancellationToken: Ct);
        entry.Should().BeOfType<PaxTarEntry>().Which.Name.Should().Be(name);
    }

    [Fact]
    public async Task Same_named_files_in_different_long_directories_verify_and_extract_apart()
    {
        const string dirOne = "x/dir_one_long_name_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/nested_level_two_bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const string dirTwo = "x/dir_two_long_name_cccccccccccccccccccccccccccccccc/nested_level_two_ddddddddddddddddddddddddddddddddddddddddddddddddd";
        var one = RandomBytes(200);
        var two = RandomBytes(300);
        var archive = await PaxArchiveAsync(($"{dirOne}/same.txt", one, HashOf(one)), ($"{dirTwo}/same.txt", two, HashOf(two)));

        var verified = await ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(archive), Ct);
        verified.Select(v => v.Name).Should().Equal($"{dirOne}/same.txt", $"{dirTwo}/same.txt");

        Directory.CreateDirectory(_root);
        await using (var decompressor = new DecompressionStream(new MemoryStream(archive)))
            await TarFile.ExtractToDirectoryAsync(decompressor, _root, true, Ct);

        (await File.ReadAllBytesAsync(Path.Combine(_root, dirOne, "same.txt"), Ct)).Should().Equal(one);
        (await File.ReadAllBytesAsync(Path.Combine(_root, dirTwo, "same.txt"), Ct)).Should().Equal(two);
        File.Exists(Path.Combine(_root, "same.txt")).Should().BeFalse();
        await ReleaseArchiveVerifier.VerifyExtractedFilesAsync(_root, verified, Ct);
    }

    /// <summary>
    /// What a pre-fix server's archive reads as: the file without its directory, the sidecar after
    /// it naming the full path. Pairing by position used to accept that; now it is an error.
    /// </summary>
    [Fact]
    public async Task File_read_under_another_name_than_its_sidecar_declares_is_rejected()
    {
        var a = RandomBytes(100);
        using var ms = new MemoryStream();
        await using (var compressor = new CompressionStream(ms))
        await using (var tar = new TarWriter(compressor))
        {
            await tar.WriteFileAsync("same.txt", a, extendedAttributes: ReleaseArchiveFormat.FileAttributes(HashOf(a)));
            await tar.WriteFileAsync("same.txt.hash", HashOf(a).GetBytes(), extendedAttributes: ReleaseArchiveFormat.SidecarAttributes("long/dir/same.txt"));
        }

        var act = () => ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(ms.ToArray()), Ct);

        (await act.Should().ThrowAsync<InvalidDataException>()).Which.Message.Should().Contain("long/dir/same.txt").And.Contain("same.txt");
    }

    [Fact]
    public async Task Archive_holding_the_same_file_twice_is_rejected()
    {
        var a = RandomBytes(100);
        var b = RandomBytes(100);
        var archive = await PaxArchiveAsync(("comp/a.bin", a, HashOf(a)), ("comp/a.bin", b, HashOf(b)));

        var act = () => ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(archive), Ct);

        (await act.Should().ThrowAsync<InvalidDataException>()).Which.Message.Should().Contain("two different files named 'comp/a.bin'");
    }

    [Fact]
    public async Task Archive_holding_the_same_content_twice_under_one_name_is_accepted()
    {
        var a = RandomBytes(100);
        var archive = await PaxArchiveAsync(("comp/a.bin", a, HashOf(a)), ("comp/a.bin", a, HashOf(a)));

        var verified = await ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(archive), Ct);

        verified.Should().HaveCount(2).And.OnlyContain(v => v.Name == "comp/a.bin");
    }

    /// <summary>
    /// Every sidecar must now find its file under exactly the name it declares, so names at the
    /// edges of the header format must read back exactly.
    /// </summary>
    [Theory]
    [InlineData(99)]
    [InlineData(100)]
    [InlineData(101)]
    [InlineData(155)]
    [InlineData(156)]
    [InlineData(256)]
    public async Task Names_at_the_header_size_limits_verify_with_their_sidecars(int length)
    {
        var name = "dir/sub/" + new string('n', length - "dir/sub/".Length - ".bin".Length) + ".bin";
        name.Length.Should().Be(length);
        var a = RandomBytes(50);

        var verified = await ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(await PaxArchiveAsync((name, a, HashOf(a)))), Ct);

        verified.Should().ContainSingle().Which.Name.Should().Be(name);
    }

    [Theory]
    [InlineData("comp/trailing-space ")]
    [InlineData("comp/trailing-dot.")]
    [InlineData("comp/sub dir/with spaces.bin")]
    [InlineData("comp/x/" + "long-directory-name-to-push-the-path-over-one-hundred-characters-in-total-aaaaaaaa/trailing-dot.")]
    public async Task Unusual_names_verify_with_their_sidecars(string name)
    {
        var a = RandomBytes(50);

        var verified = await ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(await PaxArchiveAsync((name, a, HashOf(a)))), Ct);

        verified.Should().ContainSingle().Which.Name.Should().Be(name);
    }

    /// <summary>
    /// A diff download (delta-manifest.json, chunks/, files/) carries a pax content hash on every
    /// entry, so the same verifier that checks a full download accepts it — and catches a bad entry.
    /// </summary>
    [Fact]
    public async Task Diff_archive_entries_verify_and_a_tampered_one_is_rejected()
    {
        var manifest = "{\"files\":[]}"u8.ToArray();
        var chunk = RandomBytes(256);
        var file = RandomBytes(512);

        async Task<byte[]> DiffArchiveAsync(byte[] fileContent)
        {
            using var ms = new MemoryStream();
            await using (var compressor = new CompressionStream(ms))
            await using (var tar = new TarWriter(compressor))
            {
                await tar.WriteFileAsync("delta-manifest.json", manifest, extendedAttributes: ReleaseArchiveFormat.FileAttributes(HashOf(manifest)));
                await tar.WriteFileAsync($"chunks/{HashOf(chunk).ToHexString()}", chunk, extendedAttributes: ReleaseArchiveFormat.FileAttributes(HashOf(chunk)));
                await tar.WriteFileAsync($"files/{HashOf(file).ToHexString()}", fileContent, extendedAttributes: ReleaseArchiveFormat.FileAttributes(HashOf(file)));
            }

            return ms.ToArray();
        }

        var verified = await ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(await DiffArchiveAsync(file)), Ct);
        verified.Select(v => v.Name).Should().Equal("delta-manifest.json", $"chunks/{HashOf(chunk).ToHexString()}", $"files/{HashOf(file).ToHexString()}");

        var tampered = (byte[])file.Clone();
        tampered[7] ^= 0x01;
        var tamperedArchive = await DiffArchiveAsync(tampered);
        var act = () => ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(tamperedArchive), Ct);
        await act.Should().ThrowAsync<ContentIntegrityException>();
    }

    [Fact]
    public async Task Legacy_sidecar_disagreeing_with_the_pax_hash_is_rejected()
    {
        var a = RandomBytes(100);
        using var ms = new MemoryStream();
        await using (var compressor = new CompressionStream(ms))
        await using (var tar = new TarWriter(compressor))
        {
            await tar.WriteFileAsync("a", a, extendedAttributes: ReleaseArchiveFormat.FileAttributes(HashOf(a)));
            await tar.WriteFileAsync("a.hash", HashOf(RandomBytes(5)).GetBytes(), extendedAttributes: ReleaseArchiveFormat.SidecarAttributes("a"));
        }

        var act = () => ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(ms.ToArray()), Ct);

        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task Legacy_archive_verifies_every_file()
    {
        var a = RandomBytes(10_000);
        var b = RandomBytes(0);
        var archive = await ArchiveAsync(("comp/a.bin", a, HashOf(a)), ("comp/b.bin", b, HashOf(b)));

        var verified = await ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(archive), Ct);

        verified.Should().Equal(
            new VerifiedArchiveFile("comp/a.bin", a.Length, HashOf(a)),
            new VerifiedArchiveFile("comp/b.bin", 0, HashOf(b)));
    }

    [Fact]
    public async Task Legacy_file_that_does_not_match_its_sidecar_is_named_in_the_error()
    {
        var a = RandomBytes(1000);
        var archive = await ArchiveAsync(("comp/a.bin", a, HashOf(RandomBytes(1000))));

        var act = () => ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(archive), Ct);

        (await act.Should().ThrowAsync<ContentIntegrityException>()).Which.Message.Should().Contain("comp/a.bin");
    }

    [Fact]
    public async Task File_without_a_hash_entry_cannot_be_verified()
    {
        var a = RandomBytes(1000);
        var archive = await ArchiveAsync(("comp/a.bin", a, null));

        var act = () => ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(archive), Ct);

        (await act.Should().ThrowAsync<InvalidDataException>()).Which.Message.Should().Contain("comp/a.bin");
    }

    [Fact]
    public async Task Truncated_archive_fails()
    {
        var a = RandomBytes(200_000);
        var archive = await ArchiveAsync(("comp/a.bin", a, HashOf(a)));

        var act = () => ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(archive[..(archive.Length / 2)]), Ct);

        await act.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task Legacy_release_file_named_like_a_hash_entry_is_still_paired_by_order()
    {
        var a = RandomBytes(100);
        var realHashFile = RandomBytes(32); // a genuine release file called "a.bin.hash", 32 bytes long
        var archive = await ArchiveAsync(
            ("comp/a.bin", a, HashOf(a)),
            ("comp/a.bin.hash", realHashFile, HashOf(realHashFile)));

        var verified = await ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(archive), Ct);

        verified.Select(v => v.Name).Should().Equal("comp/a.bin", "comp/a.bin.hash");
    }

    [Fact]
    public async Task Extracted_file_altered_on_disk_is_detected()
    {
        var a = RandomBytes(5000);
        var archive = await ArchiveAsync(("comp/a.bin", a, HashOf(a)));
        var verified = await ReleaseArchiveVerifier.VerifyArchiveAsync(new MemoryStream(archive), Ct);

        Directory.CreateDirectory(_root);
        await using (var decompressor = new DecompressionStream(new MemoryStream(archive)))
            await TarFile.ExtractToDirectoryAsync(decompressor, _root, true, Ct);

        await ReleaseArchiveVerifier.VerifyExtractedFilesAsync(_root, verified, Ct);

        var path = Path.Combine(_root, "comp", "a.bin");
        await using (var fs = new FileStream(path, FileMode.Append))
            fs.WriteByte(0);

        var act = () => ReleaseArchiveVerifier.VerifyExtractedFilesAsync(_root, verified, Ct);
        (await act.Should().ThrowAsync<ContentIntegrityException>()).Which.Message.Should().Contain("a.bin");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task Tar_entry_written_with_a_different_length_than_declared_is_an_error(int delta)
    {
        await using var tar = new TarWriter(new MemoryStream());

        // The header promises `declared` bytes; the callback writes one byte fewer or one more.
        const int declared = 1000;
        var payload = RandomBytes(declared + delta);
        var act = () => tar.WriteFileAsync("x", async s => await s.WriteAsync(payload), declared);

        (await act.Should().ThrowAsync<InvalidDataException>()).Which.Message.Should().Contain($"declared {declared}");
    }

    [Fact]
    public void File_content_verifier_rejects_wrong_length_and_wrong_content()
    {
        var data = RandomBytes(100);

        using (var ok = new FileContentVerifier(HashOf(data), data.Length))
        {
            ok.Append(data.AsSpan(0, 40));
            ok.Append(data.AsSpan(40));
            ok.Verify();
        }

        using (var shortRead = new FileContentVerifier(HashOf(data), data.Length))
        {
            shortRead.Append(data.AsSpan(0, 99));
            shortRead.Invoking(v => v.Verify()).Should().Throw<ContentIntegrityException>();
        }

        using (var reordered = new FileContentVerifier(HashOf(data), data.Length, "x.bin"))
        {
            reordered.Append(data.AsSpan(50));
            reordered.Append(data.AsSpan(0, 50));
            reordered.Invoking(v => v.Verify()).Should().Throw<ContentIntegrityException>().Which.Message.Should().Contain("x.bin");
        }
    }
}
