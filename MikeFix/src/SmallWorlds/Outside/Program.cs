using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;

namespace MikeFix.SmallWorlds.Outside;

/// <summary>
/// The mod's file is also a program, for the day a small world, the game or a mod is broken: dotnet MikeFix.dll. It uses nothing of the game but the
/// files of SQLite. The game itself never calls any of this.
/// </summary>
internal static class Program
{
    const string Help = """
        MikeFix, for worlds that were made smaller. Close the game or the server first.
        Without any of these commands it shows your worlds and asks what to do.

          check <world>              says if a world is sound, and what is damaged. Changes nothing
          restore <world> <backup>   puts a backup in the place of the world
          without-rest <world>       leaves out the part of the log (-wal) that can't be read
          rescue <world> <backup>    replaces damaged records, if the backup has exactly what was saved last
          to-normal <world>          makes it a normal world again, which opens without MikeFix
          finish <world>             finishes one of these if it was cut off
          help                       this text

          --yes                      doesn't ask before changing something
          --game <folder>            where Vintage Story is, if it isn't found

        Nothing is ever deleted: the old world is kept beside the new one, under another name.
        """;

    static int Main(string[] arguments)
    {
        var words = new List<string>();
        string? game = null;
        bool yes = false;
        for (int i = 0; i < arguments.Length; i++)
        {
            if (arguments[i] == "--game" && i + 1 < arguments.Length) game = arguments[++i];
            else if (arguments[i] == "--yes") yes = true;
            else words.Add(arguments[i]);
        }
        if (words is ["help" or "--help" or "-h", ..]) return Say(Help, 0);
        if (words is not ([] or ["check" or "without-rest" or "to-normal" or "finish", _] or ["restore" or "rescue", _, _])) return Say(Help, 2);
        if (!SqliteFromGame.Use(game)) return Say("Vintage Story wasn't found. Its folder is needed for the files of SQLite in it. Name it with --game <folder>", 2);
        try
        {
            return Do(words, yes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or TypeInitializationException or BadImageFormatException or DllNotFoundException)
        {
            return Say("That didn't work: " + (e.InnerException ?? e).Message, 2);
        }
    }

    // Not a part of Main: that would need SQLite before it is found.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Do(List<string> words, bool yes)
    {
        WayIn.HowToStart = WayIn.StarterIn(AppContext.BaseDirectory);
        var commands = new Commands(Console.In, Console.Out, yes, AppContext.BaseDirectory);
        try
        {
            if (words.Count == 0) return new Menu(Console.In, Console.Out, AppContext.BaseDirectory).Show();
            return words[0] switch
            {
                "check" => commands.Check(words[1]),
                "restore" => commands.Restore(words[1], words[2]),
                "without-rest" => commands.WithoutRest(words[1]),
                "rescue" => commands.Rescue(words[1], words[2]),
                "to-normal" => commands.ToNormal(words[1]),
                _ => commands.Finish(words[1])
            };
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or WorldDamagedException)
        {
            return Say("That didn't work: " + e.Message, 2);
        }
    }

    static int Say(string text, int code)
    {
        Console.WriteLine(text);
        return code;
    }
}
