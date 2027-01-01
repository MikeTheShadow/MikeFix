using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace MikeFix.Tests;

/// <summary>Finds the libraries that come with the game.</summary>
static class GameFolder
{
    /// <summary>The game that these tests were built with.</summary>
    public static readonly string Path = Environment.GetEnvironmentVariable("MIKEFIX_GAME")
        ?? typeof(GameFolder).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == "VINTAGE_STORY").Value!;

    [ModuleInitializer]
    internal static void FindLibraries()
    {
        AssemblyLoadContext.Default.Resolving += (context, name) =>
            new[] { "Lib", "Mods", "." }.Select(folder => System.IO.Path.Combine(Path, folder, name.Name + ".dll")).FirstOrDefault(File.Exists) is { } file ? context.LoadFromAssemblyPath(file) : null;
        AssemblyLoadContext.Default.ResolvingUnmanagedDll += (_, name) =>
            new[] { $"lib{name}.so", $"{name}.dll", $"lib{name}.dylib" }.Select(file => System.IO.Path.Combine(Path, "Lib", file)).FirstOrDefault(File.Exists) is { } file ? NativeLibrary.Load(file) : 0;
    }
}
