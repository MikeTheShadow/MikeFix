using System;
using System.IO;
using System.Security.Cryptography;

namespace MikeFix.SmallWorlds;

/// <summary>
/// Looks at how much is free on the disk of an open world, and keeps some room for the last saves: a file beside the world, which is given up when the disk
/// is full. How much is free isn't enough to go by. It says nothing about a limit for one user, and something else can fill the disk in a second.
/// </summary>
/// <param name="room">How much is free. May fail</param>
/// <param name="tell">Told once when it gets little</param>
/// <param name="stop">Called once when it is so little that the server has to stop while it still can save</param>
/// <param name="size">Of the reserve</param>
internal sealed class DiskRoom(string world, Func<long> room, Action<string> tell, Action<string> stop, long size = 64 << 20) : IDisposable
{
    public const string Name = ".mikefix-reserve";
    const long Little = 512L << 20, TooLittle = 256L << 20;

    readonly object gate = new();
    readonly string file = world + Name;
    bool tried, given, told, stopped;
    bool? enoughAtFirst;

    /// <summary>For every few seconds.</summary>
    public void Tick()
    {
        long? free = Free();
        enoughAtFirst ??= free is null or >= TooLittle;
        lock (gate)
        {
            if (!tried && !given && enoughAtFirst.Value) Make();
            tried = true;
        }
        if (free is not { } now) return;
        if (now >= Little * 5 / 4) told = false;
        if (now < TooLittle && enoughAtFirst.Value && !stopped)
        {
            stopped = true;
            stop($"only {now >> 20} MB are free on the disk of the world. Make room before you start again");
        }
        else if (now < Little && !told)
        {
            told = true;
            tell($"Only {now >> 20} MB are free on the disk of the world."
                + (enoughAtFirst.Value ? $" Below {TooLittle >> 20} MB the server saves and stops, so that nothing is lost." : " Make room soon: when it is full, nothing can be saved any more."));
        }
    }

    long? Free()
    {
        try { return room(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    void Make()
    {
        try
        {
            using var stream = new FileStream(file, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 0);
            if (stream.Length == size) return;
            stream.SetLength(0);
            // A disk that packs its files would keep no room for zeros.
            var part = new byte[1 << 20];
            RandomNumberGenerator.Fill(part);
            for (long left = size; left > 0; left -= part.Length)
            {
                BitConverter.TryWriteBytes(part, left);
                stream.Write(part, 0, (int)Math.Min(left, part.Length));
            }
            SafeFiles.Flush(stream);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Remove();
        }
    }

    /// <summary>For the last saves. It isn't made again in this session.</summary>
    /// <returns>If it was there</returns>
    public bool GiveUp()
    {
        lock (gate)
        {
            given = true;
            return Remove();
        }
    }

    bool Remove()
    {
        try
        {
            if (!File.Exists(file)) return false;
            File.Delete(file);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>At the end of the session: a world that is deleted later leaves nothing behind, and there is room for closing.</summary>
    public void Dispose() => GiveUp();
}
