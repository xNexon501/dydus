using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.Cabinets;

namespace Dydus.Sources.MicrosoftCatalog;

/// <summary>
/// Unpacks a small cabinet with one file, from memory to memory, with Windows' own cabinet library. WHY not
/// SetupIterateCabinet, as for driver packages: that one works on files only, and a check reads up to a few hundred
/// of these (Microsoft's sync service packs the description of a driver with many hardware IDs this way).
/// </summary>
internal sealed unsafe class MemoryCabinet
{
    private const nint Failed = -1;

    /// <summary>The handle of the file being written; handles of the cabinet itself count up from the next number.</summary>
    private const nint OutputHandle = 1;

    /// <summary>FDI opens the cabinet a few times. More open handles than this means something is wrong.</summary>
    private const int MaxOpen = 16;

    private readonly byte[] _cabinet;
    private readonly int _maxBytes;

    /// <summary>The end of the wanted file's name; null when the cabinet must hold only one file.</summary>
    private readonly string? _extension;

    // FDI keeps its own read position per handle.
    private readonly Dictionary<nint, long> _positions = [];
    private nint _nextHandle = OutputHandle + 1;
    private byte[]? _output;
    private int _written;
    private string? _problem;

    private MemoryCabinet(byte[] cabinet, int maxBytes, string? extension)
    {
        _extension = extension;
        _cabinet = cabinet;
        _maxBytes = maxBytes;
    }

    /// <summary>The cabinet's only file.</summary>
    /// <exception cref="SourceException">Not a readable cabinet, not exactly one file, or larger than <paramref name="maxBytes"/>.</exception>
    public static byte[] Unpack(byte[] cabinet, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(cabinet);
        return new MemoryCabinet(cabinet, maxBytes, extension: null).Unpack();
    }

    /// <summary>The cabinet's only file with this extension; the others are skipped.</summary>
    /// <exception cref="SourceException">Not a readable cabinet, not exactly one such file, or larger than <paramref name="maxBytes"/>.</exception>
    public static byte[] UnpackOnly(byte[] cabinet, string extension, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(cabinet);
        ArgumentException.ThrowIfNullOrEmpty(extension);
        return new MemoryCabinet(cabinet, maxBytes, extension).Unpack();
    }

    private byte[] Unpack()
    {
        // WHY kept in variables: the library calls these until FDIDestroy, and the garbage collector must not take them.
        PFNALLOC alloc = Alloc;
        PFNFREE free = Free;
        PFNOPEN open = Open;
        PFNREAD read = Read;
        PFNWRITE write = Write;
        PFNCLOSE close = Close;
        PFNSEEK seek = Seek;
        PFNFDINOTIFY notify = Notify;

        // WHY pinned on the heap: the library writes its error there until the context is destroyed.
        var error = (ERF*)NativeMemory.AllocZeroed((nuint)sizeof(ERF));
        void* context = null;
        try
        {
            context = PInvoke.FDICreate(alloc, free, open, read, write, close, seek, FDICREATE_CPU_TYPE.cpuUNKNOWN, error);
            if (context is null)
            {
                throw new SourceException("Windows' cabinet library could not be started.");
            }

            bool ok;
            fixed (byte* name = "blob.cab\0"u8)
            fixed (byte* path = "\0"u8)
            {
                ok = PInvoke.FDICopy(context, new PSTR(name), new PSTR(path), 0, notify, null!, null);
            }

            if (!ok || _problem is not null || _output is null || _written != _output.Length)
            {
                throw new SourceException($"A cabinet from Microsoft can't be unpacked: {_problem ?? $"cabinet error {error->erfOper}"}.");
            }

            return _output;
        }
        finally
        {
            if (context is not null)
            {
                PInvoke.FDIDestroy(context);
            }

            NativeMemory.Free(error);
            GC.KeepAlive(alloc);
            GC.KeepAlive(free);
            GC.KeepAlive(open);
            GC.KeepAlive(read);
            GC.KeepAlive(write);
            GC.KeepAlive(close);
            GC.KeepAlive(seek);
            GC.KeepAlive(notify);
        }
    }

    // None of the callbacks may throw: the exception would have to cross the library's native code.
    private static void* Alloc(uint size)
    {
        try
        {
            return NativeMemory.Alloc(size);
        }
        catch (OutOfMemoryException)
        {
            return null;
        }
    }

    private static void Free(void* memory) => NativeMemory.Free(memory);

    private nint Open(PSTR file, int flags, int mode)
    {
        if (_positions.Count >= MaxOpen)
        {
            return Failed;
        }

        nint handle = _nextHandle++;
        _positions[handle] = 0;
        return handle;
    }

    private uint Read(nint handle, void* buffer, uint size)
    {
        if (!_positions.TryGetValue(handle, out long position))
        {
            return uint.MaxValue;
        }

        int count = (int)Math.Min(size, Math.Max(0, _cabinet.Length - position));
        if (count > 0)
        {
            Marshal.Copy(_cabinet, (int)position, (nint)buffer, count);
            _positions[handle] = position + count;
        }

        return (uint)count;
    }

    private uint Write(nint handle, void* buffer, uint size)
    {
        if (handle != OutputHandle || _output is null || size > (uint)(_output.Length - _written))
        {
            _problem ??= "it holds more data than it says";
            return uint.MaxValue;
        }

        Marshal.Copy((nint)buffer, _output, _written, (int)size);
        _written += (int)size;
        return size;
    }

    private int Close(nint handle)
    {
        _positions.Remove(handle);
        return 0;
    }

    private int Seek(nint handle, int distance, int origin)
    {
        if (!_positions.TryGetValue(handle, out long position))
        {
            return -1;
        }

        long target = distance + origin switch
        {
            0 => 0,
            1 => position,
            _ => (long)_cabinet.Length,
        };
        if (target < 0 || target > _cabinet.Length)
        {
            return -1;
        }

        _positions[handle] = target;
        return (int)target;
    }

    private nint Notify(FDINOTIFICATIONTYPE type, FDINOTIFICATION* info)
    {
        switch (type)
        {
            case FDINOTIFICATIONTYPE.fdintCOPY_FILE:
                if (_extension is not null && Marshal.PtrToStringAnsi((nint)info->psz1.Value)?.EndsWith(_extension, StringComparison.OrdinalIgnoreCase) != true)
                {
                    // 0 = skip this file.
                    return 0;
                }

                if (_output is not null)
                {
                    _problem = $"it holds more than one {_extension ?? "file"}";
                    return Failed;
                }

                if (info->cb < 0 || info->cb > _maxBytes)
                {
                    _problem = $"its file has {info->cb} bytes, more than the {_maxBytes} allowed";
                    return Failed;
                }

                // The limit is a few megabytes, so running out of memory here is not a case of its own.
                _output = new byte[info->cb];
                return OutputHandle;

            case FDINOTIFICATIONTYPE.fdintCLOSE_FILE_INFO:
                return 1;

            case FDINOTIFICATIONTYPE.fdintPARTIAL_FILE:
            case FDINOTIFICATIONTYPE.fdintNEXT_CABINET:
                _problem = "it is a part of a split cabinet";
                return Failed;

            default:
                return 0;
        }
    }
}
