using Dydus.Windows.Trust;
using SharpCompress.Archives.SevenZip;
using static Dydus.Windows.Tests.Trust.SevenZipTestArchive;

namespace Dydus.Windows.Tests.Trust;

/// <summary>
/// Unpacking a 7z archive on several threads. What the library gives on one thread is the measure: the same files, and an error where it
/// has one.
/// </summary>
public sealed class SolidUnpackerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dydus-test-").FullName;

    /// <summary>A gap no file is as long as.</summary>
    private const long EveryRunAlone = 1L << 40;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <param name="maxGap">0: a file is written from its start to its end by one thread. The others share it.</param>
    [Theory]
    [InlineData(1, EveryRunAlone)]
    [InlineData(2, EveryRunAlone)]
    [InlineData(6, EveryRunAlone)]
    [InlineData(6, 600)]
    [InlineData(2, 0)]
    [InlineData(6, 0)]
    public void TryUnpack_GivesTheFilesTheLibraryGives(int threads, long maxGap)
    {
        var random = new Random(7);
        for (int round = 0; round < 6; round++)
        {
            var blocks = Enumerable.Range(0, 3).Select(b =>
            {
                var files = Enumerable.Range(0, 12).Select(f => new Entry($"{b}/{f}.dll", Calls(random, 1 + random.Next(random.Next(9_000))))).ToArray();
                int size = files.Sum(f => f.Data.Length);

                // Many runs are shorter than a call, and most files lie in more than one.
                int[] runs = [.. Enumerable.Range(0, 60).Select(_ => 1 + random.Next(size - 1)).SelectMany(at => new[] { at, at + 3 }).Where(at => at < size).Distinct().Order()];
                return new Block(b != 1, runs, files);
            }).ToArray();
            byte[] archive = Build(blocks);

            var expected = ByTheLibrary(archive);
            Assert.All(blocks.SelectMany(b => b.Files), f => Assert.Equal(f.Data, expected[f.Name]));
            AssertSame(expected, Unpack(archive, blocks, threads, maxGap: maxGap));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void TryUnpack_ACallAcrossTwoRuns(int threads)
    {
        for (int shift = -1; shift <= 6; shift++)
        {
            byte[] data = [.. Enumerable.Repeat((byte)0x90, 40)];
            byte[] call = [0xE8, 0x10, 0x20, 0x00, 0x00];
            call.CopyTo(data, 20);
            var block = new Block(true, [20 + shift], new Entry("a.sys", data[..23]), new Entry("b.sys", data[23..]));

            AssertSame(new() { ["a.sys"] = data[..23], ["b.sys"] = data[23..] }, Unpack(Build(block), [block], threads));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void TryUnpack_ARunThatLooksLikeCallsForMoreThanTheBuffer(int threads)
    {
        // Where the calls in it start is only known from the run before.
        byte[] data = [.. Calls(new Random(3), 500), .. Enumerable.Repeat((byte)0xE8, (1 << 20) + 700), .. Calls(new Random(4), 500)];
        var block = new Block(true, [498, 1 << 20], new Entry("a.dll", data));

        AssertSame(new() { ["a.dll"] = data }, Unpack(Build(block), [block], threads));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void TryUnpack_OnlyTheRunsWithAWantedFile(int threads)
    {
        // The first run and the last one are damaged; the second one is only there to say how its last bytes end.
        byte[] data = Calls(new Random(5), 4_000);
        var block = new Block(true, [1_000, 2_000, 3_000], new Entry("skipped", data[..1_998]), new Entry("wanted", data[1_998..2_900]), new Entry("after", data[2_900..]))
        {
            Damage = packed =>
            {
                packed.AsSpan(100, 50).Clear();
                packed.AsSpan(packed.Length - 100, 50).Clear();
                return packed;
            },
        };

        AssertSame(new() { ["wanted"] = data[1_998..2_900] }, Unpack(Build(block), [block], threads, name => name == "wanted"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void TryUnpack_WrongChecksum_IsRefusedAndNoFileStaysOpen(int threads)
    {
        var random = new Random(6);
        var files = Enumerable.Range(0, 40).Select(i => new Entry($"{i}.dll", Calls(random, 20_000), Crc: i == 11 ? 1u : null)).ToArray();
        var block = new Block(true, [.. Enumerable.Range(1, 39).Select(i => i * 20_000)], files);

        var ex = Assert.Throws<PackageVerificationException>(() => Unpack(Build(block), [block], threads));
        Assert.Contains("'11.dll' is damaged", ex.Message, StringComparison.Ordinal);
        AssertNothingIsOpen();
    }

    public static TheoryData<string, Func<byte[], byte[]>> BrokenData => new()
    {
        { "ends in a chunk", packed => packed[..^300] },
        { "ends between two chunks", packed => packed[..503] },
        { "ends in the head of a chunk", packed => packed[..505] },
        { "end mark too early", packed => Changed(packed, 503, 0) },
        { "first chunk refers to data before it", packed => Changed(packed, 0, 2) },
        { "unknown kind of chunk", packed => Changed(packed, 503, 3) },
        { "nothing", _ => [] },
    };

    [Theory]
    [MemberData(nameof(BrokenData), DisableDiscoveryEnumeration = true)]
    public void TryUnpack_BrokenData_IsRefused(string what, Func<byte[], byte[]> damage)
    {
        var block = new Block(false, [500], new Entry("a.dll", Calls(new Random(8), 1_000))) { Damage = damage };

        Assert.True(Record.Exception(() => Unpack(Build(block), [block], threads: 2)) is InvalidDataException, what);
        Assert.Throws<PackageVerificationException>(() => Extract(Build(block)));
        AssertNothingIsOpen();
    }

    [Fact]
    public void TryUnpack_AlreadyCancelled_WritesNothing()
    {
        var block = new Block(false, [], new Entry("a.dll", new byte[10]));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var ex = Assert.ThrowsAny<OperationCanceledException>(() => Unpack(Build(block), [block], threads: 2, stop: cancelled));
        Assert.Equal(cancelled.Token, ex.CancellationToken);
        Assert.Empty(Written());
    }

    [Fact]
    public void TryUnpack_CancelledAtAnyMoment_EndsAllThreads()
    {
        var random = new Random(9);
        var files = Enumerable.Range(0, 30).Select(i => new Entry($"{i}.dll", Calls(random, 50_000))).ToArray();
        var block = new Block(true, [.. Enumerable.Range(1, 59).Select(i => i * 25_000)], files);
        byte[] archive = Build(block);
        for (int i = 0; i < 12; i++)
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(i));
            try
            {
                Assert.Equal(files.Length, Unpack(archive, [block], threads: 4, stop: stop).Count);
            }
            catch (OperationCanceledException ex)
            {
                Assert.Equal(stop.Token, ex.CancellationToken);
            }

            AssertNothingIsOpen();
        }
    }

    [Fact]
    public void TryUnpack_AFileThatIsAlreadyThere_IsAnOutputErrorAndStaysAsItIs()
    {
        var block = new Block(false, [], new Entry("a.dll", new byte[10]));
        byte[] archive = Build(block);
        string there = Path.Combine(Directory.CreateDirectory(Path.Combine(_dir, "out")).FullName, "a.dll");
        File.WriteAllText(there, "mine");

        // WHY the mark: a full disk ends up the same way, and must not be reported as a broken vendor package.
        var ex = Assert.Throws<IOException>(() => TryUnpack(archive, [block], Path.GetDirectoryName(there)!));
        Assert.True(ex.Data.Contains(SelfExtractingArchive.OutputFailure));
        Assert.Equal("mine", File.ReadAllText(there));
    }

    [Fact]
    public void TryUnpack_FilesThatDoNotFillTheBlocks_AreLeftToTheLibrary()
    {
        var block = new Block(false, [], new Entry("a.dll", new byte[10]), new Entry("b.dll", new byte[20]));
        byte[] archive = Build(block);
        long[][] wrong = [[10], [10, 20, 1], [10, 19], [20, 20], [30, 0], [40, -10], [long.MaxValue, 20]];

        Assert.All(wrong, sizes =>
        {
            Assert.False(TryUnpack(archive, [new Block(false, [], [.. sizes.Select((size, i) => new Entry($"{i}", [], Size: size))])], _dir));
            Assert.Empty(Written());
        });
    }

    [Fact]
    public void Extract_WhatOnlyTheLibraryUnderstands_ComesFromTheLibrary()
    {
        // The second block holds more than the archive says: the library stops at the last file. The first block is on disk by then.
        byte[] data = Calls(new Random(10), 3_000);
        byte[] archive = Build(
            new Block(true, [1_000], new Entry("a.dll", data)),
            new Block(true, [], new Entry("b.dll", data[..2_000])) { Damage = packed => [.. packed[..^1], 2, 0, 9, .. new byte[10], 0] });

        AssertSame(new() { ["a.dll"] = data, ["b.dll"] = data[..2_000] }, Extract(archive));
    }

    [Theory]
    [InlineData("../evil.dll")]
    [InlineData("C:/evil.dll")]
    [InlineData("x/NUL.dll")]
    [InlineData("A.DLL")]
    public void Extract_UnsafeOrDoubleName_WritesNothing(string name)
    {
        byte[] archive = Build(new Block(true, [15], new Entry("a.dll", new byte[20]), new Entry(name, new byte[20])));

        Assert.Throws<PackageVerificationException>(() => Extract(archive));
        Assert.Empty(Written());
        Assert.False(File.Exists(Path.Combine(_dir, "evil.dll")));
    }

    [Fact]
    public void Extract_ALink_WritesNothing()
    {
        byte[] archive = Build(new Block(false, [], new Entry("a.dll", new byte[20]), new Entry("link", "a.dll"u8.ToArray(), Attributes: (uint)FileAttributes.ReparsePoint)));

        var ex = Assert.Throws<PackageVerificationException>(() => Extract(archive));
        Assert.Contains("a link", ex.Message, StringComparison.Ordinal);
        Assert.Empty(Written());
    }

    [Fact]
    public void Extract_Encrypted_IsRefused()
    {
        byte[] archive = Build(new Block(false, [], new Entry("a.dll", new byte[20])) { Method = Aes });

        Assert.Null(Layout(archive));
        Assert.Throws<PackageVerificationException>(() => Extract(archive));
        Assert.Empty(Written());
    }

    [Fact]
    public void Extract_EmptyFiles_AreWrittenToo()
    {
        byte[] archive = Build(new Block(true, [], new Entry("empty.txt", []), new Entry("a.dll", new byte[20]), new Entry("x/last.txt", [])));

        AssertSame(new() { ["empty.txt"] = [], ["a.dll"] = new byte[20], ["x\\last.txt"] = [] }, Extract(archive));
    }

    [Fact]
    public void Extract_SizesThatAddUpToZero_AreRefused()
    {
        // Four times 2^62 bytes: added up without a check that is 0. Nothing is wanted of them, so only the sum can tell.
        var huge = Enumerable.Range(0, 4).Select(i => new Block(false, [], new Entry($"skipped/{i}", new byte[10], Size: 1L << 62)));
        byte[] archive = Build([new Block(false, [], new Entry("wanted/a.dll", new byte[20])), .. huge]);

        Assert.Throws<PackageVerificationException>(() => Extract(archive, "wanted"));
        Assert.Empty(Written());
    }

    /// <summary>WHY the checksums of the headers are made right again: the library refuses the archive for them, and nothing else is tried.</summary>
    [Fact]
    public void Extract_AnyByteOfTheHeaderChanged_NeverGivesFilesTheLibraryDoesNot()
    {
        byte[] data = Calls(new Random(11), 60);
        byte[] archive = Build(new Block(true, [20], new Entry("a", data[..30]), new Entry("b", data[30..])), new Block(false, [], new Entry("c", data)));
        int accepted = 0;
        for (int at = HeaderOf(archive); at < archive.Length; at++)
        {
            byte[] changed = [.. archive];
            changed[at] ^= (byte)(1 << (at % 8));
            Seal(changed);
            Dictionary<string, byte[]> files;
            try
            {
                files = Extract(changed);
            }
            catch (PackageVerificationException)
            {
                continue;
            }

            accepted++;
            AssertSame(ByTheLibrary(changed).ToDictionary(f => f.Key.Replace('/', '\\'), f => f.Value), files);
        }

        // Names and attributes may change without harm.
        Assert.NotEqual(0, accepted);
    }

    [Fact]
    public void Layout_FindsTheBlocks()
    {
        byte[] archive = Build(
            new Block(true, [5], new Entry("a", new byte[10]), new Entry("empty", []), new Entry("b", new byte[20])),
            new Block(false, [], new Entry("c", new byte[7])));

        Assert.Equal([new SolidBlock(32, 37, 30, 20, X86: true, Files: 2), new SolidBlock(69, 11, 7, 20, X86: false, Files: 1)], Layout(archive)!);
    }

    [Theory]
    [InlineData(12, 16_000, 0, 34, 5)]
    [InlineData(32, 16_000, 0, 40, 6)]
    [InlineData(64, 16_000, 0, 10, 7)]
    [InlineData(4, 16_000, 0, 34, 1)]
    [InlineData(2, 16_000, 0, 34, 0)]
    [InlineData(1, 16_000, 0, 34, 0)]
    [InlineData(12, 500, 0, 34, 3)]
    [InlineData(12, 100, 0, 34, 0)]
    [InlineData(12, 0, 0, 34, 0)]
    [InlineData(12, 16_000, 0, 130, 1)]
    [InlineData(12, 16_000, 170, 34, 2)]
    [InlineData(12, 500, 170, 34, 0)]
    public void MoreThreads_FollowsTheCoresAndTheFreeMemory(int processors, long freeMb, long takenMb, long eachMb, int expected) =>
        Assert.Equal(expected, SolidUnpacker.MoreThreads(processors, freeMb << 20, takenMb << 20, eachMb << 20));

    [Fact]
    public void X86Calls_InPieces_GiveTheSameAsAtOnce()
    {
        byte[] plain = Calls(new Random(12), 3_000);
        byte[] filtered = Filter(plain);
        for (int piece = 1; piece < 40; piece++)
        {
            byte[] data = [.. filtered];
            uint state = 0;
            int at = 0;
            for (int end = piece; at < data.Length - 4; end += piece)
            {
                at += X86Calls.Undo(data.AsSpan(at, Math.Min(end, data.Length) - at), at, ref state);
            }

            Assert.Equal(plain, data);
        }
    }

    [Fact]
    public void Crc32Pieces_JoinToTheChecksumOfTheWhole()
    {
        byte[] data = Calls(new Random(13), 70_000);
        uint whole = Checksum(data);

        Assert.All([0, 1, 2, 255, 256, 65_535, 65_536, 69_999, 70_000], at =>
            Assert.Equal(whole, Crc32Pieces.Join(Checksum(data.AsSpan(0, at)), Checksum(data.AsSpan(at)), data.Length - at)));
    }

    /// <summary>Bytes as in the code of a program, but with far more calls, also some that overlap.</summary>
    private static byte[] Calls(Random random, int count)
    {
        byte[] data = new byte[count];
        for (int i = 0; i < count; i++)
        {
            data[i] = random.Next(8) switch { 0 => 0xE8, 1 => 0xE9, 2 or 3 => 0x00, 4 => 0xFF, _ => (byte)random.Next(256) };
        }

        return data;
    }

    private static byte[] Changed(byte[] data, int at, byte value)
    {
        data[at] = value;
        return data;
    }

    private static Dictionary<string, byte[]> ByTheLibrary(byte[] archive)
    {
        var files = new Dictionary<string, byte[]>();
        using var opened = SevenZipArchive.OpenArchive(new MemoryStream(archive));
        using var reader = opened.ExtractAllEntries();
        while (reader.MoveToNextEntry())
        {
            using var data = new MemoryStream();
            using var entry = reader.OpenEntryStream();
            entry.CopyTo(data);
            files.Add(reader.Entry.Key!, data.ToArray());
        }

        return files;
    }

    private static void AssertSame(Dictionary<string, byte[]> expected, Dictionary<string, byte[]> actual)
    {
        Assert.Equal(expected.Keys.Order(), actual.Keys.Order());
        Assert.All(expected, f => Assert.True(f.Value.AsSpan().SequenceEqual(actual[f.Key]), f.Key));
    }

    private IReadOnlyList<SolidBlock>? Layout(byte[] archive)
    {
        using var file = File.OpenHandle(Save(archive));
        return SevenZipLayout.Read(file, 0, archive.Length, CancellationToken.None);
    }

    /// <summary>With every run on its own, however short; no thread count of the PC, no fallback.</summary>
    private bool TryUnpack(byte[] archive, Block[] blocks, string target, int threads = 1, Func<string, bool>? wanted = null, CancellationTokenSource? stop = null, long maxGap = EveryRunAlone)
    {
        var files = blocks.SelectMany(b => b.Files).Select(f =>
            new PackedFile(f.Name, wanted?.Invoke(f.Name) != false ? Path.Combine(target, f.Name) : null, f.Size ?? f.Data.Length, f.Crc ?? Checksum(f.Data))).ToList();
        using var file = File.OpenHandle(Save(archive));
        return SolidUnpacker.TryUnpack(file, SevenZipLayout.Read(file, 0, archive.Length, CancellationToken.None)!, files, stop?.Token ?? CancellationToken.None, threads, minRun: 1, maxGap);
    }

    private Dictionary<string, byte[]> Unpack(byte[] archive, Block[] blocks, int threads, Func<string, bool>? wanted = null, CancellationTokenSource? stop = null, long maxGap = EveryRunAlone)
    {
        string target = NewTarget();
        Assert.True(TryUnpack(archive, blocks, target, threads, wanted, stop, maxGap));
        return Written().ToDictionary(f => Path.GetRelativePath(target, f).Replace('\\', '/'), File.ReadAllBytes);
    }

    /// <summary>The way a vendor's package goes; its files, with their paths in the target folder.</summary>
    private Dictionary<string, byte[]> Extract(byte[] archive, string? folder = null)
    {
        string target = NewTarget();
        using var stream = new FileStream(TestPe.Write(_dir, archive), FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.DeleteOnClose);
        var files = folder is null
            ? SelfExtractingArchive.ExtractAll(stream, target, CancellationToken.None)
            : SelfExtractingArchive.ExtractFolders(stream, [folder], target, CancellationToken.None);
        return files.ToDictionary(f => f, f => File.ReadAllBytes(Path.Combine(target, f)));
    }

    private string Save(byte[] archive)
    {
        string path = Path.Combine(_dir, "archive.7z");
        File.WriteAllBytes(path, archive);
        return path;
    }

    private string NewTarget()
    {
        string target = Path.Combine(_dir, "out");
        if (Directory.Exists(target))
        {
            Directory.Delete(target, recursive: true);
        }

        return Directory.CreateDirectory(target).FullName;
    }

    private IEnumerable<string> Written() =>
        Directory.Exists(Path.Combine(_dir, "out")) ? Directory.EnumerateFiles(Path.Combine(_dir, "out"), "*", SearchOption.AllDirectories) : [];

    /// <summary>No thread may still write when the caller deletes the folder.</summary>
    private void AssertNothingIsOpen() => Assert.All(Written(), f => File.Open(f, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
}
