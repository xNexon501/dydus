using System.Runtime.ExceptionServices;
using Microsoft.Win32.SafeHandles;
using SharpCompress.Common;
using SharpCompress.Compressors.LZMA;
using SharpCompress.Compressors.Xz;
using Windows.Win32;
using Windows.Win32.System.SystemInformation;

namespace Dydus.Windows.Trust;

/// <summary>A file in a solid block.</summary>
/// <param name="Name">Its path in the archive.</param>
/// <param name="Target">The full path to write it to, already checked; null to leave it out.</param>
/// <param name="Crc">The CRC-32 the archive stores for it.</param>
internal sealed record PackedFile(string Name, string? Target, long Size, uint Crc);

/// <summary>
/// Unpacks the solid blocks of a 7z archive (<see cref="SevenZipLayout"/>) on several threads. 7-Zip packs a large block in runs of
/// four dictionary sizes (64 MB for AMD) that don't refer to each other, each on its own thread, and they can be unpacked the same
/// way; runs without a file we want are skipped. Nothing is kept in memory but a dictionary per thread: every thread writes to the
/// files straight away. Every file must have the size and the checksum the archive says, whichever threads wrote it.
/// </summary>
internal sealed class SolidUnpacker : IDisposable
{
    /// <summary>Bytes unpacked and written at a time.</summary>
    private const int Chunk = 1 << 20;

    /// <summary>
    /// How far into a file another thread may start. WHY: Windows fills what is skipped with zeros, and the data is written over them
    /// later. AMD's package was written one and a half times that way, and on a slow SSD it took longer than on one thread (2026-12-28).
    /// </summary>
    private const long MaxGap = 8 << 20;

    /// <summary>For the dictionaries of all threads that join a first one, in the whole process.</summary>
    private const long MaxMoreMemory = 256L << 20;

    /// <summary>WHY for the whole process: a run checks up to four packages at the same time.</summary>
    private static readonly SemaphoreSlim _slots = new(MaxThreads(Environment.ProcessorCount));

    private static readonly Lock _memory = new();

    /// <summary>What the joining threads of all packages may use now. Only touched under <see cref="_memory"/>.</summary>
    private static long _memoryTaken;

    private readonly SafeFileHandle _archive;
    private readonly IReadOnlyList<(SolidBlock Block, Extent[] Files)> _blocks;
    private readonly long _minRun;
    private readonly long _maxGap;
    private readonly CancellationTokenSource _stop;
    private readonly Lock _next = new();
    private readonly IEnumerator<IReadOnlyList<Run>> _chains;
    private ExceptionDispatchInfo? _failure;

    private SolidUnpacker(SafeFileHandle archive, IReadOnlyList<(SolidBlock Block, Extent[] Files)> blocks, long minRun, long maxGap, CancellationToken ct)
    {
        _archive = archive;
        _blocks = blocks;
        _minRun = minRun;
        _maxGap = maxGap;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _chains = Chains().GetEnumerator();
    }

    /// <summary>
    /// Unpacks the wanted <paramref name="files"/>. False, with nothing written, when the blocks and the files don't belong
    /// together; the library has to unpack the archive then.
    /// </summary>
    /// <param name="files">Every file of the archive with content, in the order they are stored.</param>
    /// <param name="threads">0 for as many as the PC is good for (<see cref="MoreThreads"/>).</param>
    /// <param name="minRun">Shorter runs are unpacked together with the next one. WHY: each start needs a new dictionary.</param>
    /// <param name="maxGap">See <see cref="MaxGap"/>.</param>
    /// <exception cref="PackageVerificationException">A file does not match its checksum.</exception>
    /// <exception cref="InvalidDataException">The packed data is broken; the library's decoder has more types for that.</exception>
    /// <exception cref="IOException">Writing failed; marked with <see cref="SelfExtractingArchive.OutputFailure"/>.</exception>
    public static bool TryUnpack(SafeFileHandle archive, IReadOnlyList<SolidBlock> blocks, IReadOnlyList<PackedFile> files, CancellationToken ct, int threads = 0, long minRun = 8 << 20, long maxGap = MaxGap)
    {
        var parts = new List<(SolidBlock Block, Extent[] Files)>(blocks.Count);
        int next = 0;
        foreach (var block in blocks)
        {
            if (block.Files > files.Count - next)
            {
                return false;
            }

            var extents = new Extent[block.Files];
            long at = 0;
            for (int i = 0; i < extents.Length; i++)
            {
                var file = files[next++];
                if (file.Size <= 0 || file.Size > block.Size - at)
                {
                    return false;
                }

                extents[i] = new Extent(file, at);
                at += file.Size;
            }

            if (at != block.Size)
            {
                return false;
            }

            parts.Add((block, extents));
        }

        if (next != files.Count)
        {
            return false;
        }

        using var unpacker = new SolidUnpacker(archive, parts, minRun, maxGap, ct);
        if (threads > 0)
        {
            unpacker.UnpackAll(threads, ct);
            return true;
        }

        var needed = parts.Where(p => p.Files.Any(f => f.File.Target is not null)).Select(p => p.Block).ToList();
        if (needed.Count == 0)
        {
            return true;
        }

        // WHY not more threads than there can be runs: most packages are small and have a single one.
        long runs = needed.Sum(b => (b.Size / minRun) + 1);
        long each = needed.Max(b => MemoryOfOne(Math.Min(DictionaryBytes(b.Dictionary), b.Size)));
        int more;
        lock (_memory)
        {
            more = (int)Math.Min(runs - 1, MoreThreads(Environment.ProcessorCount, FreeMemory(), _memoryTaken, each));
            _memoryTaken += more * each;
        }

        try
        {
            unpacker.UnpackAll(1 + more, ct);
        }
        finally
        {
            lock (_memory)
            {
                _memoryTaken -= more * each;
            }
        }

        return true;
    }

    /// <summary>
    /// How many threads may join the first one: a small PC gets none, and it is unpacked one run at a time, with the memory the library
    /// takes too. WHY at most a quarter of what is free: the install, Defender and the file cache need the rest.
    /// </summary>
    /// <param name="free">Memory free now, in bytes.</param>
    /// <param name="taken">What other packages were promised.</param>
    /// <param name="each">What one thread needs.</param>
    internal static int MoreThreads(int processors, long free, long taken, long each) =>
        (int)Math.Clamp((Math.Min(MaxMoreMemory, free / 4) - taken) / each, 0, MaxThreads(processors) - 1);

    /// <summary>WHY half of the logical processors: an install may run next to it, and the second thread of a core adds little here.</summary>
    private static int MaxThreads(int processors) => Math.Clamp(processors / 2, 1, 8);

    /// <summary>WHY twice the dictionary: the library doubles its buffer until the dictionary fits, and the smaller ones stay in the array pool.</summary>
    private static long MemoryOfOne(long dictionary) => (2 * Math.Min(dictionary, DictionarySizeLimits.Lzma2)) + (2 * Chunk);

    private static unsafe long FreeMemory()
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)sizeof(MEMORYSTATUSEX) };

        // WHY also what can be committed: with a small page file or none that runs out first, and then every program gets errors.
        return PInvoke.GlobalMemoryStatusEx(ref status) ? (long)Math.Min(status.ullAvailPhys, status.ullAvailPageFile) : 0;
    }

    /// <summary>As LZMA2 defines its property byte.</summary>
    private static long DictionaryBytes(byte property) => (2L | (uint)(property & 1)) << ((property / 2) + 11);

    private void UnpackAll(int threads, CancellationToken ct)
    {
        // WHY threads of their own: the downloads' answers need the thread pool, and unpacking would hold it for seconds.
        var others = new List<Thread>(threads - 1);
        try
        {
            while (others.Count < threads - 1)
            {
                var other = new Thread(Work) { IsBackground = true, Name = "unpack" };
                other.Start();
                others.Add(other);
            }

            Work();
        }
        catch
        {
            // A thread could not be started (no memory).
            _stop.Cancel();
            throw;
        }
        finally
        {
            // WHY wait whatever happened: the caller deletes the files after an error, so nobody may still write to them.
            foreach (var other in others)
            {
                other.Join();
            }

            foreach (var file in _blocks.SelectMany(b => b.Files))
            {
                file.Close();
            }
        }

        if (_failure?.SourceException is OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
        }

        _failure?.Throw();

        // WHY: a file is checked when its last byte is written, so one that never got it was not checked at all.
        if (_blocks.SelectMany(b => b.Files).FirstOrDefault(f => f.File.Target is not null && !f.IsChecked) is { } missing)
        {
            throw new InvalidDataException($"'{missing.File.Name}' was not unpacked completely.");
        }
    }

    private void Work()
    {
        // WHY nothing outside the try: an exception that leaves a thread ends the whole program.
        try
        {
            byte[] buffer = new byte[Chunk + X86Calls.Longest];
            while (true)
            {
                // WHY the place before the runs, and kept for all of them: a run may have to wait for the one before it, and that one
                // must never wait for a place in turn.
                _slots.Wait(_stop.Token);
                try
                {
                    IReadOnlyList<Run> chain;
                    lock (_next)
                    {
                        if (!_chains.MoveNext())
                        {
                            return;
                        }

                        chain = _chains.Current;
                    }

                    foreach (var run in chain)
                    {
                        Unpack(run, buffer);
                    }
                }
                finally
                {
                    _slots.Release();
                }
            }
        }
        catch (Exception ex)
        {
            // WHY the first one: it stops the others, and what they say after that is only that they were stopped.
            Interlocked.CompareExchange(ref _failure, ExceptionDispatchInfo.Capture(ex), null);
            _stop.Cancel();
        }
    }

    /// <summary>
    /// The runs in groups for one thread each, in the order they are stored: a run that goes on in the middle of a file belongs to the
    /// one before it (<see cref="MaxGap"/>). Only read under <see cref="_next"/>.
    /// </summary>
    private IEnumerable<IReadOnlyList<Run>> Chains()
    {
        var chain = new List<Run>();
        foreach (var run in Runs())
        {
            if (chain.Count > 0 && !run.Files.Any(f => f.File.Target is not null && f.Start < run.Offset - _maxGap && f.End > run.Offset))
            {
                yield return chain;
                chain = [];
            }

            chain.Add(run);
        }

        if (chain.Count > 0)
        {
            yield return chain;
        }
    }

    /// <summary>The runs that have to be unpacked, in the order they are stored.</summary>
    private IEnumerable<Run> Runs()
    {
        foreach (var (block, files) in _blocks)
        {
            var wanted = files.Where(f => f.File.Target is not null).ToList();
            if (wanted.Count == 0)
            {
                continue;
            }

            // WHY four more: whether the last bytes are part of a call shows only in those after them.
            int more = block.X86 ? X86Calls.Longest - 1 : 0;
            var runs = Split(block, files, Math.Min(block.Size, wanted[^1].End + more));
            var needed = runs.ConvertAll(r => wanted.Exists(f => f.Start < r.Offset + r.Size && f.End + more > r.Offset));
            Seam? before = null;
            for (int i = 0; i < runs.Count; i++)
            {
                // WHY also the one before a needed one: how its last bytes end decides about the first ones here.
                bool nextNeeded = block.X86 && i + 1 < runs.Count && needed[i + 1];
                if (needed[i] || nextNeeded)
                {
                    var after = nextNeeded ? new Seam(runs[i + 1].Offset) : null;
                    yield return runs[i] with { Before = before, After = after };
                    before = after;
                }
            }
        }
    }

    /// <summary>
    /// The runs of a block up to <paramref name="end"/>: LZMA2 stores the data in chunks of at most 2 MB, and one that says "forget
    /// what was before" starts a new run.
    /// </summary>
    private List<Run> Split(SolidBlock block, Extent[] files, long end)
    {
        var runs = new List<Run>();
        Span<byte> head = stackalloc byte[6];
        long pack = 0;
        long size = 0;
        while (true)
        {
            _stop.Token.ThrowIfCancellationRequested();
            bool done = size == block.Size;
            int read = done ? 0 : RandomAccess.Read(_archive, head[..(int)Math.Min(head.Length, block.PackSize - pack)], block.PackOffset + pack);
            bool fresh = read > 0 && head[0] is 1 or >= 0xE0;
            if (runs.Count == 0 && !fresh)
            {
                throw new InvalidDataException("A solid block does not start with a dictionary of its own.");
            }

            if (done || (fresh && (runs.Count == 0 || size - runs[^1].Offset >= _minRun)))
            {
                if (runs.Count > 0)
                {
                    runs[^1] = runs[^1] with { PackSize = block.PackOffset + pack - runs[^1].PackOffset, Size = size - runs[^1].Offset };
                    if (done || size >= end)
                    {
                        return runs;
                    }
                }

                runs.Add(new Run(block, files, block.PackOffset + pack, 0, size, 0));
            }

            // A chunk: 0 ends the stream, 1 and 2 hold plain bytes, from 0x80 on it is LZMA.
            int length = read == 0 ? 0 : head[0] switch
            {
                1 or 2 => 3,
                >= 0xC0 => 6,
                >= 0x80 => 5,
                _ => 0,
            };
            if (length == 0 || read < length)
            {
                throw new InvalidDataException("A solid block is cut off.");
            }

            int low = (head[1] << 8) | head[2];
            size += (length == 3 ? low : ((head[0] & 0x1F) << 16) | low) + 1;
            pack += length + (length == 3 ? low : (head[3] << 8) | head[4]) + 1;
            if (size > block.Size || pack > block.PackSize)
            {
                throw new InvalidDataException("A solid block is longer than the archive says.");
            }
        }
    }

    private void Unpack(Run run, byte[] buffer)
    {
        using var packed = new BufferedStream(new SelfExtractingArchive.WindowStream(_archive, run.PackOffset, run.PackSize, _stop.Token), 1 << 16);
        using var lzma = LzmaStream.Create([run.Block.Dictionary], packed, run.PackSize, run.Size, null, isLzma2: true, leaveOpen: true);
        var writer = new Writer(run.Files);
        bool x86 = run.Block.X86;

        // Where the first byte of the buffer belongs, and how many of its bytes still wait for the ones after them.
        long position = run.Offset;
        int waiting = 0;
        uint state = 0;
        var before = run.Before;
        for (long left = run.Size; left > 0;)
        {
            _stop.Token.ThrowIfCancellationRequested();
            int count = (int)Math.Min(Chunk, left);
            lzma.ReadExactly(buffer, waiting, count);
            left -= count;
            int from = 0;
            int to = waiting + count;
            if (before is not null)
            {
                from = X86Calls.FreshStart(buffer.AsSpan(0, to));
                if (from < 0)
                {
                    // Every fifth byte looks like a call: only the run before can tell what these bytes are.
                    (state, byte[] tail) = before.WaitForTail(_stop.Token);
                    buffer.AsSpan(0, to).CopyTo(buffer.AsSpan(tail.Length));
                    tail.CopyTo(buffer.AsSpan());
                    position -= tail.Length;
                    (from, to) = (0, to + tail.Length);
                }
                else if (before.AddHead(buffer.AsSpan(0, from).ToArray()) is { } joined)
                {
                    WriteSeam(run, joined);
                }

                before = null;
            }

            var data = buffer.AsSpan(from, to - from);
            position += from;
            int final = x86 ? X86Calls.Undo(data, position, ref state) : data.Length;
            writer.Write(position, data[..final]);
            position += final;
            waiting = data.Length - final;
            data[final..].CopyTo(buffer);
        }

        if (run.After is { } after)
        {
            if (after.AddTail(state, buffer.AsSpan(0, waiting).ToArray()) is { } joined)
            {
                WriteSeam(run, joined);
            }
        }
        else if (position + waiting == run.Block.Size)
        {
            writer.Write(position, buffer.AsSpan(0, waiting));
        }

        writer.EndPiece();
    }

    /// <summary>The last bytes of one run and the first ones of the next, once both are there.</summary>
    private static void WriteSeam(Run run, Joined joined)
    {
        uint state = joined.State;
        X86Calls.Undo(joined.Bytes, joined.Position, ref state);
        var writer = new Writer(run.Files);
        writer.Write(joined.Position, joined.Bytes);
        writer.EndPiece();
    }

    public void Dispose()
    {
        _chains.Dispose();
        _stop.Dispose();
    }

    /// <summary>Data that can be unpacked without what was before it.</summary>
    /// <param name="PackOffset">In the archive's file.</param>
    /// <param name="Offset">In the unpacked block.</param>
    private sealed record Run(SolidBlock Block, Extent[] Files, long PackOffset, long PackSize, long Offset, long Size)
    {
        /// <summary>What it shares with the run before and the one after; null when that one is not unpacked or the block has no filter.</summary>
        public Seam? Before { get; init; }

        public Seam? After { get; init; }
    }

    private sealed record Joined(long Position, uint State, byte[] Bytes);

    /// <summary>
    /// Where two runs of a filtered block meet. The filter went over the whole block, so a call can lie across: the thread that comes
    /// second gets the last bytes of the one run and the first ones of the other.
    /// </summary>
    /// <param name="at">The start of the later run in the block.</param>
    private sealed class Seam(long at)
    {
        private readonly TaskCompletionSource<(uint State, byte[] Bytes)> _tail = new();
        private readonly Lock _lock = new();
        private byte[]? _head;

        public Joined? AddHead(byte[] bytes)
        {
            lock (_lock)
            {
                _head = bytes;
                return Join();
            }
        }

        public Joined? AddTail(uint state, byte[] bytes)
        {
            lock (_lock)
            {
                _tail.SetResult((state, bytes));
                return Join();
            }
        }

        public (uint State, byte[] Bytes) WaitForTail(CancellationToken ct)
        {
            _tail.Task.Wait(ct);
            return _tail.Task.Result;
        }

        private Joined? Join()
        {
            if (_head is null || !_tail.Task.IsCompleted)
            {
                return null;
            }

            var (state, end) = _tail.Task.Result;
            return new Joined(at - end.Length, state, [.. end, .. _head]);
        }
    }

    /// <summary>A file and its place in the unpacked block.</summary>
    private sealed class Extent(PackedFile file, long start)
    {
        private readonly Lock _lock = new();
        private readonly List<(long Offset, long Length, uint Crc)> _pieces = [];
        private SafeFileHandle? _handle;
        private long _written;

        public PackedFile File => file;

        public long Start => start;

        public long End => start + file.Size;

        /// <summary>Complete, with the right checksum.</summary>
        public bool IsChecked { get; private set; }

        public void Write(long offset, ReadOnlySpan<byte> data)
        {
            try
            {
                SafeFileHandle handle;
                lock (_lock)
                {
                    handle = _handle ??= Create();
                }

                RandomAccess.Write(handle, data, offset);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ex.Data[SelfExtractingArchive.OutputFailure] = true;
                throw;
            }
        }

        private SafeFileHandle Create()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file.Target!)!);
            return System.IO.File.OpenHandle(file.Target!, FileMode.CreateNew, FileAccess.Write, FileShare.None, FileOptions.None, file.Size);
        }

        /// <summary>Notes the checksum of a piece one thread has written; with the last piece the file is closed and checked.</summary>
        public void Add(long offset, long length, uint crc)
        {
            lock (_lock)
            {
                _pieces.Add((offset, length, crc));
                if ((_written += length) < file.Size)
                {
                    return;
                }
            }

            Close();
            uint whole = 0;
            long at = 0;
            foreach (var piece in _pieces.OrderBy(p => p.Offset))
            {
                if (piece.Offset != at)
                {
                    throw new InvalidDataException($"'{file.Name}' has a gap.");
                }

                whole = Crc32Pieces.Join(whole, piece.Crc, piece.Length);
                at += piece.Length;
            }

            if (at != file.Size || whole != file.Crc)
            {
                throw new PackageVerificationException($"'{file.Name}' is damaged (checksum mismatch).");
            }

            IsChecked = true;
        }

        public void Close()
        {
            _handle?.Dispose();
            _handle = null;
        }
    }

    /// <summary>Writes what one thread unpacks to the files it belongs to, and leaves out the rest.</summary>
    private sealed class Writer(Extent[] files)
    {
        private int _index = -1;
        private long _pieceStart;
        private long _pieceLength;
        private uint _crc;

        /// <summary>The data comes without a gap.</summary>
        public void Write(long position, ReadOnlySpan<byte> data)
        {
            while (!data.IsEmpty)
            {
                if (_index < 0 || position == files[_index].End)
                {
                    EndPiece();
                    _index = _index < 0 ? Array.FindIndex(files, f => f.End > position) : _index + 1;
                    (_pieceStart, _pieceLength, _crc) = (position - files[_index].Start, 0, Crc32.DefaultSeed);
                }

                var file = files[_index];
                int count = (int)Math.Min(data.Length, file.End - position);
                if (file.File.Target is not null)
                {
                    file.Write(position - file.Start, data[..count]);
                    _crc = Crc32.Update(_crc, data[..count]);
                }

                _pieceLength += count;
                position += count;
                data = data[count..];
            }
        }

        public void EndPiece()
        {
            if (_index >= 0 && _pieceLength > 0 && files[_index].File.Target is not null)
            {
                files[_index].Add(_pieceStart, _pieceLength, ~_crc);
            }

            _pieceLength = 0;
        }
    }
}
