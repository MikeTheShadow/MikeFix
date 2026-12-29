using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace MikeFix.SmallWorlds.Outside;

/// <summary>
/// The files of SQLite come with the game. They are all that is needed of it, so this also works if the game itself doesn't start any more.
/// Nothing in here may use them: that would ask for them before they are found.
/// </summary>
internal static class SqliteFromGame
{
    const string Needed = "Microsoft.Data.Sqlite.dll";

    /// <param name="game">Where the player says the game is. Only there is looked then</param>
    /// <returns>If they were found</returns>
    public static bool Use(string? game)
    {
        string? folder = (game != null ? [game] : Places()).SelectMany(place => new[] { Path.Combine(place, "Lib"), place }).FirstOrDefault(place => File.Exists(Path.Combine(place, Needed)));
        if (folder == null) return false;
        AssemblyLoadContext.Default.Resolving += (context, name) => Path.Combine(folder, name.Name + ".dll") is var file && File.Exists(file) ? context.LoadFromAssemblyPath(Path.GetFullPath(file)) : null;
        AssemblyLoadContext.Default.ResolvingUnmanagedDll += (_, name) =>
        {
            foreach (var file in new[] { name + ".dll", "lib" + name + ".so", "lib" + name + ".dylib", name })
            {
                if (File.Exists(Path.Combine(folder, file)) && NativeLibrary.TryLoad(Path.GetFullPath(Path.Combine(folder, file)), out nint library)) return library;
            }
            return 0;
        };
        return true;
    }

    static IEnumerable<string> Places()
    {
        yield return AppContext.BaseDirectory;
        if (Environment.GetEnvironmentVariable("VINTAGE_STORY") is { Length: > 0 } given) yield return given;
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Vintagestory");
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Vintagestory");
        }
        else if (OperatingSystem.IsMacOS())
        {
            foreach (var app in new[] { "/Applications/Vintage Story.app", Path.Combine(home, "Applications/Vintage Story.app") })
            {
                yield return Path.Combine(app, "Contents/Resources");
                yield return Path.Combine(app, "Contents/MacOS");
                yield return app;
            }
        }
        else
        {
            yield return "/opt/vintagestory";
            yield return "/usr/share/vintagestory";
            yield return Path.Combine(home, "ApplicationData/vintagestory");
            yield return Path.Combine(home, "vintagestory");
        }
    }
}
