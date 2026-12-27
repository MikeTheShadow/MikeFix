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
    /// <param name="pageSize">Of the world. The one in the log may be what is damaged. And reading it from the world file would be a trap: on Linux and
    /// macOS, closing any file takes away all locks that this program has on it, also those of SQLite</param>
    public static bool HasSavesAfterDamage(string world, int pageSize)
    {
        if (new FileInfo(world + "-wal") is not { Exists: true, Length: > HeaderBytes }) return false;
        using var file = new FileStream(world + "-wal", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20);
        var header = new byte[HeaderBytes];
        file.ReadExactly(header);
        uint magic = Number(header);
        bool bigEndian = magic == (Magic | 1);
        bool sound = (magic | 1) == (Magic | 1) && Number(header.AsSpan(4)) == Version
            && new Checksum().Of(header.AsSpan(0, 24), bigEndian) == Checksum.At(header.AsSpan(24));
        if (sound) return HasSavesAfterDamage(file, header, pageSize, true, bigEndian);
        // The order of the bytes may be what is damaged.
        if (HasSavesAfterDamage(file, header, pageSize, false, false)) return true;
        file.Position = HeaderBytes;
        return HasSavesAfterDamage(file, header, pageSize, false, true);
    }

    static bool HasSavesAfterDamage(FileStream file, byte[] header, int pageSize, bool headerSound, bool bigEndian)
    {
        bool sound = headerSound;

        // Every start of a new log has another number, in the header and at each page. Without a sound header, the pages only have to agree with each other.
        ulong number = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(16)), numberBefore = 0;
        var before = Checksum.At(header.AsSpan(24));
        // SQLite flushes the header before it writes the first page. So a page that fits a damaged header was saved.
        bool endsStep = !headerSound, first = true;
        var page = new byte[PageHeaderBytes + pageSize];
        while (file.ReadAtLeast(page, page.Length, false) == page.Length)
        {
            ulong own = BinaryPrimitives.ReadUInt64BigEndian(page.AsSpan(8));
            var stored = Checksum.At(page.AsSpan(16));
            // There is no page 0, but zeros would fit the checksum of zeros.
            bool fits = Number(page) != 0 && before.Of(page.AsSpan(0, 8), bigEndian).Of(page.AsSpan(PageHeaderBytes), bigEndian) == stored;
            if (sound) sound = fits && own == number;
            else if (fits && endsStep && (headerSound ? own == number : first || own == numberBefore)) return true;
            first = false;
            endsStep = Number(page.AsSpan(4)) != 0;
            before = stored;
            numberBefore = own;
        }
        return false;
    }

    /// <summary>
    /// Makes sure that the log is on the disk and not only in the memory of the system. If flushing failed before, the system may have given up on writing
    /// a step, but still shows it to every program, and says that all is flushed. New saves behind that step would be lost with it when the power goes off.
    /// Whoever calls this keeps all others from writing to the log meanwhile.
    /// </summary>
    public static void WriteAgain(string world)
    {
        if (new FileInfo(world + "-wal") is not { Exists: true, Length: > 0 }) return;
        using var file = new FileStream(world + "-wal", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 0);
        var part = new byte[1 << 20];
        long at = 0;
        while (RandomAccess.Read(file.SafeFileHandle, part, at) is > 0 and var length)
        {
            RandomAccess.Write(file.SafeFileHandle, part.AsSpan(0, length), at);
            at += length;
        }
        SafeFiles.Flush(file);
    }
}
