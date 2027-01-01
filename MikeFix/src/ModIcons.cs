using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using SkiaSharp;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.Client;
using Vintagestory.Common;

namespace MikeFix;

/// <summary>
/// The menu, the client and the server each read every mod's icon at full size, some of them 2048 pixels wide and
/// 16 MB large, for a list that draws them about 100 pixels wide. MikeFix isn't running yet when that happens, so
/// they are made smaller once a world has loaded.
/// </summary>
internal static class ModIcons
{
    /// <summary>Enough for the list of mods on a 4K screen with a large interface.</summary>
    public const int MaxSize = 256;

    static readonly AccessTools.FieldRef<ModLoader, Dictionary<string, ModContainer>> loadedMods = AccessTools.FieldRefAccess<ModLoader, Dictionary<string, ModContainer>>("loadedMods");


    /// <summary>On its own, because a dedicated server may not have everything the menu's code needs.</summary>
    static class Menu
    {
        static readonly AccessTools.FieldRef<ScreenManager, List<ModContainer>> allMods = AccessTools.FieldRefAccess<ScreenManager, List<ModContainer>>("allMods");
        static readonly AccessTools.FieldRef<ScreenManager, List<ModContainer>> verifiedMods = AccessTools.FieldRefAccess<ScreenManager, List<ModContainer>>("verifiedMods");

        public static IEnumerable<ModContainer> Mods() => ClientProgram.screenManager is { } menu ? allMods(menu).Concat(verifiedMods(menu)) : [];
    }

    /// <summary>The icons of this side's mods and, on the client, of the menu's list.</summary>
    public static List<BitmapExternal> Collect(ICoreAPI api)
    {
        var mods = new List<ModContainer>();
        if (api.ModLoader is ModLoader loader) mods.AddRange(loadedMods(loader).Values);
        if (api is ICoreClientAPI) mods.AddRange(Menu.Mods());
        return mods.Select(m => m?.Icon).OfType<BitmapExternal>().Distinct(ReferenceEqualityComparer.Instance).Cast<BitmapExternal>().ToList();
    }

    /// <summary>
    /// Works out the smaller pictures on this thread and swaps them on the main thread, which is the one that draws
    /// them. Everyone holding an icon gets the smaller picture, since the icon itself stays the same object.
    /// </summary>
    public static void Shrink(List<BitmapExternal> icons, Action<Action> onMainThread, ILogger log)
    {
        var sw = Stopwatch.StartNew();
        var smaller = new List<(BitmapExternal Icon, SKBitmap Old, SKBitmap New)>();
        foreach (var icon in icons)
        {
            if (bitmapOf(icon) is { } old && Smaller(old) is { } bitmap) smaller.Add((icon, old, bitmap));
        }
        long freed = smaller.Sum(s => (long)s.Old.ByteCount - s.New.ByteCount);
        long ms = sw.ElapsedMilliseconds;
        onMainThread(() =>
        {
            foreach (var (icon, old, bitmap) in smaller)
            {
                if (!ReferenceEquals(bitmapOf(icon), old)) { bitmap.Dispose(); continue; }
                bitmapOf(icon) = bitmap; // the old one is freed once nobody uses it: another thread may be reading it for the next world
            }
            log.Notification("Made {0:N0} of {1:N0} mod icons smaller, {2} freed, in {3} ms", smaller.Count, icons.Count, HeapCompactor.Mb(freed), ms);
        });
    }

    static readonly AccessTools.FieldRef<BitmapExternal, SKBitmap?> bitmapOf = AccessTools.FieldRefAccess<BitmapExternal, SKBitmap?>("bitmap");

    /// <summary>Null if it is small enough already, or can't be made smaller.</summary>
    public static SKBitmap? Smaller(SKBitmap bitmap)
    {
        int longest = Math.Max(bitmap.Width, bitmap.Height);
        if (longest <= MaxSize) return null;
        int Scaled(int size) => Math.Max(1, (int)Math.Round((double)size * MaxSize / longest));
        return bitmap.Resize(new SKImageInfo(Scaled(bitmap.Width), Scaled(bitmap.Height), bitmap.ColorType, bitmap.AlphaType),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
    }
}
