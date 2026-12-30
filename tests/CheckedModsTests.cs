using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Xunit;

namespace MikeFix.Tests;

/// <summary>Compares the list with the mods themselves. They aren't part of this repository: MIKEFIX_CHECKED_MODS names a folder with their zips. Without it there is nothing to compare.</summary>
[Collection("config")]
public class CheckedModsTests
{
    [Fact]
    public void The_list_fits_the_mods_that_were_checked()
    {
        if (Environment.GetEnvironmentVariable("MIKEFIX_CHECKED_MODS") is not { Length: > 0 } folder) return;
        var folderOfDlls = Directory.CreateTempSubdirectory("mikefix-checked");
        try
        {
            foreach (var zip in Directory.GetFiles(folder, "*.zip"))
            {
                using var archive = ZipFile.OpenRead(zip);
                foreach (var dll in archive.Entries.Where(e => e.Name.EndsWith(".dll"))) dll.ExtractToFile(Path.Combine(folderOfDlls.FullName, dll.Name), true);
            }
            var types = Directory.GetFiles(folderOfDlls.FullName, "*.dll").SelectMany(f => AccessTools.GetTypesFromAssembly(Assembly.LoadFrom(f))).ToList();
            var found = CheckedMods.Known.Select(e =>
            {
                int dot = e.Patch.LastIndexOf('.');
                var method = types.FirstOrDefault(t => t.FullName == e.Patch[..Math.Max(dot, 0)])?.GetMethod(e.Patch[(dot + 1)..], AccessTools.all);
                return (e.Patch, Listed: e.Fingerprint + " " + e.Takes, Now: method == null ? "not there" : KnownCode.FingerprintWithCalled(method) + " " + CheckedMods.Parameters(method));
            }).ToList();
            Assert.True(found.All(f => f.Listed == f.Now), string.Join("\n", found));
        }
        finally { folderOfDlls.Delete(true); }
    }
}
