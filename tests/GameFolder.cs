using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace MikeFix.Tests;

/// <summary>Finds the libraries that come with the game.</summary>
static class GameFolder
{
    static readonly string game = Environment.GetEnvironmentVariable("VINTAGE_STORY") ?? "/opt/vintagestory";

    [ModuleInitializer]
    internal static void FindLibraries() => AssemblyLoadContext.Default.Resolving += (context, name) =>
        new[] { "Lib", "Mods", "." }.Select(folder => Path.Combine(game, folder, name.Name + ".dll")).FirstOrDefault(File.Exists) is { } file ? context.LoadFromAssemblyPath(file) : null;
}
