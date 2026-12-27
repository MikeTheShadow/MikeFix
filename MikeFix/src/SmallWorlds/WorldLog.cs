using System;
using System.Buffers.Binary;
using System.IO;

namespace MikeFix.SmallWorlds;

/// <summary>
/// Looks for saves that come after damage in the log. SQLite reads the log up to the first spot that isn't right, takes the rest for a step that was cut
/// off by a crash, and writes over it with the next save. Usually that is so, but not if a whole step was saved after that spot.
///
/// The log is a header of 32 bytes and then pages, each with a header of 24 bytes in front. The checksum of each page goes on from the one stored with the
/// page before it. So a page that fits the stored checksum of a page that ended a step is the beginning of a later step.
///
/// What can't be told apart from a crash: damage in the last step, or of exactly the checksum that ends the step before it.
/// </summary>
internal static class WorldLog
{
    const int HeaderBytes = 32, PageHeaderBytes = 24;
    const uint Magic = 0x377f0682, Version = 3007000;

    readonly record struct Checksum(uint A, uint B)
    {
        public Checksum Of(ReadOnlySpan<byte> data, bool bigEndian)
        {
            uint a = A, b = B;
            for (int i = 0; i + 8 <= data.Length; i += 8)
            {
                a = unchecked(a + Word(data[i..], bigEndian) + b);
                b = unchecked(b + Word(data[(i + 4)..], bigEndian) + a);
            }
            return new(a, b);
        }

        static uint Word(ReadOnlySpan<byte> data, bool bigEndian) => bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(data) : BinaryPrimitives.ReadUInt32LittleEndian(data);

        public static Checksum At(ReadOnlySpan<byte> data) => new(Number(data), Number(data[4..]));
    }

    static uint Number(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt32BigEndian(data);

    /// <param name="world">The world file. Its log has the same name with "-wal" behind it</param>
    public static bool HasSavesAfterDamage(string world)
    {
        if (new FileInfo(world + "-wal") is not { Exists: true, Length: > HeaderBytes }) return false;
        using var file = new FileStream(world + "-wal", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20);
        var header = new byte[HeaderBytes];
        file.ReadExactly(header);
        uint magic = Number(header);
        bool bigEndian = magic == (Magic | 1);
        bool sound = (magic | 1) == (Magic | 1) && Number(header.AsSpan(4)) == Version
            && new Checksum().Of(header.AsSpan(0, 24), bigEndian) == Checksum.At(header.AsSpan(24));
        bool headerSound = sound;

        // Every start of a new log has another number, in the header and at each page. Without a sound header, the pages only have to agree with each other.
        ulong number = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(16)), numberBefore = 0;
        var before = Checksum.At(header.AsSpan(24));
        bool endsStep = false;
        var page = new byte[PageHeaderBytes + PageSize(world)];
        while (file.ReadAtLeast(page, page.Length, false) == page.Length)
        {
            ulong own = BinaryPrimitives.ReadUInt64BigEndian(page.AsSpan(8));
            var stored = Checksum.At(page.AsSpan(16));
            bool fits = before.Of(page.AsSpan(0, 8), bigEndian).Of(page.AsSpan(PageHeaderBytes), bigEndian) == stored;
            if (sound) sound = fits && own == number;
            else if (fits && endsStep && own == (headerSound ? number : numberBefore)) return true;
            endsStep = Number(page.AsSpan(4)) != 0;
            before = stored;
            numberBefore = own;
        }
        return false;
    }

    /// <summary>From the header of the world file: the one in the log may be what is damaged.</summary>
    static int PageSize(string world)
    {
        Span<byte> size = stackalloc byte[2];
        using var file = new FileStream(world, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
        file.Position = 16;
        file.ReadExactly(size);
        int bytes = BinaryPrimitives.ReadUInt16BigEndian(size);
        return bytes == 1 ? 65536 : bytes is >= 512 and <= 32768 ? bytes : 4096;
    }
}
