using System;
using System.IO;

namespace MikeFix.SmallWorlds;

/// <summary>
/// Reads a file of which some bytes are going to be locked. On Windows, nobody else can read what SQLite has locked, not even the same program through another handle. These bytes are read before,
/// and never change: SQLite keeps nothing there.
/// </summary>
internal sealed class AroundLock : Stream
{
    readonly Stream file;
    readonly long at;
    readonly int length;
    readonly byte[] locked;

    /// <summary>Before the lock is taken.</summary>
    /// <param name="file">Must not read more than it is asked for</param>
    public AroundLock(Stream file, long at, int length)
    {
        (this.file, this.at, this.length) = (file, at, length);
        locked = new byte[Math.Clamp(file.Length - at, 0, length)];
        if (locked.Length == 0) return;
        file.Position = at;
        file.ReadExactly(locked);
        file.Position = 0;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => file.Length;
    public override long Position { get => file.Position; set => file.Position = value; }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        long from = file.Position - at;
        if (from >= length) return file.Read(buffer);
        // Also if the file ends before: it is enough to ask for a locked byte.
        if (from < 0) return file.Read(buffer[..(int)Math.Min(buffer.Length, -from)]);
        if (Math.Clamp(file.Length - at, 0, length) != locked.Length) throw new IOException("The file has grown since it was opened. Try again");
        int count = Math.Clamp(locked.Length - (int)from, 0, buffer.Length);
        locked.AsSpan((int)from, count).CopyTo(buffer);
        file.Position += count;
        return count;
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => file.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
