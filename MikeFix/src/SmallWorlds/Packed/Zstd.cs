using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace MikeFix.SmallWorlds.Packed;

/// <summary>
/// The library that comes with the game. This is the only place that calls it, so no other can hand it a wrong length. Every pointer in here is to an array
/// whose length goes with it, and what the library frees is only freed when nobody uses it any more.
/// </summary>
internal static class ZstdLibrary
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate nint Make();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate nuint Free(nint context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate nint MakePacking(ref byte bytes, nuint length, int level);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate nint MakeUnpacking(ref byte bytes, nuint length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate nuint Bound(nuint length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate uint Failed(nuint result);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate nuint Set(ZstdHandle context, int parameter, int value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate nuint Use(ZstdHandle context, ZstdHandle dictionary);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate nuint Work(ZstdHandle context, ref byte to, nuint room, ref byte from, nuint length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate nuint WorkAtLevel(ZstdHandle context, ref byte to, nuint room, ref byte from, nuint length, int level);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate nuint WorkWith(ZstdHandle context, ref byte to, nuint room, ref byte from, nuint length, ZstdHandle dictionary);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate ulong Opened(ref byte from, nuint length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate nuint FrameLength(ref byte from, nuint length);

    static readonly nint library = Find();

    /// <summary>Where it was found. Null if the system knows it only by its name.</summary>
    public static string? Place { get; private set; }

    /// <summary>What it is called beside a program of ours.</summary>
    public static string Name => OperatingSystem.IsWindows() ? "libzstd.dll" : OperatingSystem.IsMacOS() ? "libzstd.dylib" : "libzstd.so";

    public static readonly Make NewPacker = Get<Make>("ZSTD_createCCtx"), NewUnpacker = Get<Make>("ZSTD_createDCtx");
    public static readonly Free FreePacker = Get<Free>("ZSTD_freeCCtx"), FreeUnpacker = Get<Free>("ZSTD_freeDCtx"),
        FreePackingDictionary = Get<Free>("ZSTD_freeCDict"), FreeUnpackingDictionary = Get<Free>("ZSTD_freeDDict");
    public static readonly MakePacking NewPackingDictionary = Get<MakePacking>("ZSTD_createCDict");
    public static readonly MakeUnpacking NewUnpackingDictionary = Get<MakeUnpacking>("ZSTD_createDDict");
    public static readonly Bound MostPacked = Get<Bound>("ZSTD_compressBound");
    public static readonly Failed HasFailed = Get<Failed>("ZSTD_isError");
    public static readonly Set SetParameter = Get<Set>("ZSTD_CCtx_setParameter");
    public static readonly Use UseDictionary = Get<Use>("ZSTD_CCtx_refCDict");
    public static readonly Work Pack = Get<Work>("ZSTD_compress2"), Unpack = Get<Work>("ZSTD_decompressDCtx");
    public static readonly WorkAtLevel PackAtLevel = Get<WorkAtLevel>("ZSTD_compressCCtx");
    public static readonly WorkWith UnpackWith = Get<WorkWith>("ZSTD_decompress_usingDDict");
    public static readonly Opened OpenedLength = Get<Opened>("ZSTD_getFrameContentSize");
    public static readonly FrameLength LengthOfFrame = Get<FrameLength>("ZSTD_findFrameCompressedSize");

    static T Get<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));

    /// <summary>In the game's folder first. For the program outside, it lies beside this file. A Linux version of the game may come without it.</summary>
    static nint Find()
    {
        string file = Name;
        string? game = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(assembly => assembly.GetName().Name == "VintagestoryLib")?.Location is { Length: > 0 } place ? Path.GetDirectoryName(place) : null;
        string?[] folders = [game, AppContext.BaseDirectory, Path.GetDirectoryName(typeof(Microsoft.Data.Sqlite.SqliteConnection).Assembly.Location), Environment.GetEnvironmentVariable("VINTAGE_STORY")];
        foreach (var folder in folders.Where(folder => !string.IsNullOrEmpty(folder)))
        foreach (var path in new[] { Path.Combine(folder!, "Lib", file), Path.Combine(folder!, file) })
        {
            if (!File.Exists(path) || !NativeLibrary.TryLoad(Path.GetFullPath(path), out nint found)) continue;
            Place = Path.GetFullPath(path);
            return found;
        }
        return NativeLibrary.TryLoad(OperatingSystem.IsLinux() ? file + ".1" : file, out nint other) ? other : throw new DllNotFoundException($"{file} was not found. It belongs to Vintage Story");
    }
}

/// <summary>Something the library has made. It isn't freed while a call uses it.</summary>
internal sealed class ZstdHandle : SafeHandle
{
    readonly ZstdLibrary.Free free;

    public ZstdHandle(nint made, ZstdLibrary.Free free) : base(0, true)
    {
        this.free = free;
        if (made == 0) throw new OutOfMemoryException("zstd got no memory");
        SetHandle(made);
    }

    public override bool IsInvalid => handle == 0;
    protected override bool ReleaseHandle() => ZstdLibrary.HasFailed(free(handle)) == 0;
}

/// <summary>Bytes that both sides know, so that they don't have to be in every frame. Many threads may use one at the same time.</summary>
internal sealed class ZstdDictionary : IDisposable
{
    const int Level = 9;
    internal readonly ZstdHandle Packing, Unpacking;

    public ZstdDictionary(byte[] content)
    {
        // Then zstd would take it for one with tables of its own.
        if (content.Length == 0 || IsMade(content)) throw new ArgumentException("This can't be used as a dictionary", nameof(content));
        Packing = new(ZstdLibrary.NewPackingDictionary(ref content[0], (nuint)content.Length, Level), ZstdLibrary.FreePackingDictionary);
        Unpacking = new(ZstdLibrary.NewUnpackingDictionary(ref content[0], (nuint)content.Length), ZstdLibrary.FreeUnpackingDictionary);
    }

    public static bool IsMade(ReadOnlySpan<byte> content) => content.StartsWith((ReadOnlySpan<byte>)[0x37, 0xA4, 0x30, 0xEC]);

    public void Dispose()
    {
        Packing.Dispose();
        Unpacking.Dispose();
    }
}

/// <summary>Packs and unpacks whole frames. Only for one thread at a time.</summary>
internal sealed class Zstd : IDisposable
{
    const int LevelParameter = 100, SizeParameter = 200, SumParameter = 201;
    const int MostInBlock = 128 << 10, LeastForBlock = 4;

    /// <summary>What the game uses for its own frames.</summary>
    public const int GameLevel = -3;

    readonly ZstdHandle packer = new(ZstdLibrary.NewPacker(), ZstdLibrary.FreePacker), unpacker = new(ZstdLibrary.NewUnpacker(), ZstdLibrary.FreeUnpacker);
    readonly ZstdDictionary? dictionary;
    byte[] room = [];
    // For empty spans, which have no first byte.
    byte nothing;

    public Zstd(ZstdDictionary? dictionary = null)
    {
        this.dictionary = dictionary;
        if (dictionary == null) return;
        // The packer refers to it from now on, without keeping it.
        bool kept = false;
        dictionary.Packing.DangerousAddRef(ref kept);
        Checked(ZstdLibrary.UseDictionary(packer, dictionary.Packing));
    }

    /// <summary>A frame with a checksum of its own.</summary>
    /// <param name="level">With a dictionary, its own level counts</param>
    public byte[] Pack(ReadOnlySpan<byte> content, int level)
    {
        // Every time: a frame for the game takes them away again, or not, as the version of zstd likes.
        Checked(ZstdLibrary.SetParameter(packer, SizeParameter, 1));
        Checked(ZstdLibrary.SetParameter(packer, SumParameter, 1));
        Checked(ZstdLibrary.SetParameter(packer, LevelParameter, level));
        MakeRoom(content.Length);
        int length = Checked(ZstdLibrary.Pack(packer, ref room[0], (nuint)room.Length, ref First(content), (nuint)content.Length));
        GC.KeepAlive(dictionary);
        return room.AsSpan(0, length).ToArray();
    }

    /// <summary>A frame as the game makes them.</summary>
    public byte[] PackForGame(ReadOnlySpan<byte> content, int level = GameLevel)
    {
        MakeRoom(content.Length);
        int length = Checked(ZstdLibrary.PackAtLevel(packer, ref room[0], (nuint)room.Length, ref First(content), (nuint)content.Length, level));
        return room.AsSpan(0, length).ToArray();
    }

    void MakeRoom(int length)
    {
        int most = checked((int)ZstdLibrary.MostPacked((nuint)length));
        if (room.Length < most) room = new byte[most];
    }

    static int Checked(nuint result) => ZstdLibrary.HasFailed(result) == 0 ? checked((int)result) : throw new InvalidOperationException($"zstd failed with {unchecked((long)result)}");

    ref byte First(ReadOnlySpan<byte> span)
    {
        if (span.IsEmpty) return ref nothing;
        return ref MemoryMarshal.GetReference(span);
    }

    /// <param name="most">How many bytes it may be at most when opened</param>
    public byte[] Unpack(ReadOnlySpan<byte> frame, int most)
    {
        byte[] opened = new byte[LengthOf(frame, most)];
        Open(frame, opened);
        return opened;
    }

    /// <param name="buffer">Is replaced by a larger one if it is too small</param>
    /// <returns>How much of the buffer is used</returns>
    public int Unpack(ReadOnlySpan<byte> frame, int most, ref byte[] buffer)
    {
        int length = LengthOf(frame, most);
        if (buffer.Length < length) buffer = new byte[Math.Min((long)most, Math.Max(length, buffer.Length * 2L))];
        Open(frame, buffer.AsSpan(0, length));
        return length;
    }

    /// <summary>How much it is when opened, if this is exactly one frame that says so. Nothing is allocated for what can't be true.</summary>
    static int LengthOf(ReadOnlySpan<byte> frame, int most)
    {
        // Bit 4 of the head means nothing, and zstd ignores it.
        if (frame.Length < 6 || !frame.StartsWith((ReadOnlySpan<byte>)[0x28, 0xB5, 0x2F, 0xFD]) || (frame[4] & 16) != 0) throw new PackedDataException("This is not a frame of zstd");
        ref byte first = ref MemoryMarshal.GetReference(frame);
        ulong opened = ZstdLibrary.OpenedLength(ref first, (nuint)frame.Length);
        // Not known, or damaged: the two highest numbers.
        if (opened > int.MaxValue) throw new PackedDataException("A frame doesn't name its size");
        if (opened > (ulong)most) throw new PackedDataException($"A frame has {opened} bytes, and may have {most} at most");
        if (opened > (ulong)(frame.Length / LeastForBlock + 1) * MostInBlock) throw new PackedDataException("A frame claims more than it can hold");
        nuint length = ZstdLibrary.LengthOfFrame(ref first, (nuint)frame.Length);
        if (ZstdLibrary.HasFailed(length) != 0 || length != (nuint)frame.Length) throw new PackedDataException("A frame is cut off, or something is behind it");
        return (int)opened;
    }

    void Open(ReadOnlySpan<byte> frame, Span<byte> to)
    {
        ref byte from = ref MemoryMarshal.GetReference(frame), first = ref First(to);
        nuint length = dictionary == null
            ? ZstdLibrary.Unpack(unpacker, ref first, (nuint)to.Length, ref from, (nuint)frame.Length)
            : ZstdLibrary.UnpackWith(unpacker, ref first, (nuint)to.Length, ref from, (nuint)frame.Length, dictionary.Unpacking);
        if (ZstdLibrary.HasFailed(length) != 0 || length != (nuint)to.Length) throw new PackedDataException("A frame is damaged");
    }

    public void Dispose()
    {
        if (packer.IsClosed) return;
        packer.Dispose();
        unpacker.Dispose();
        dictionary?.Packing.DangerousRelease();
    }
}
