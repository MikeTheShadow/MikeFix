using System;
using System.Collections.Generic;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;

namespace MikeFix;

/// <summary>
/// Reads the images for the texture atlases on all helper cores (instead of two), and computes each
/// texture's average and random particle colors in Stage C across all cores.
/// </summary>
internal static class AtlasImagesPatch
{
    static readonly int Loops = Math.Clamp(Environment.ProcessorCount * 2 / 3, 2, 16);

    delegate void LoadBitmaps(TextureAtlasManager self, BakedBitmap[] bitmaps);
    static LoadBitmaps load = null!;

    static readonly float[] equalWeight = [0.25f, 0.25f, 0.25f, 0.25f];

    /// <summary>Set while this thread is in one of the loops started here.</summary>
    [ThreadStatic] static bool inLoop;

    public static void Apply(Harmony harmony)
    {
        var method = AccessTools.Method(typeof(TextureAtlasManager), "LoadBitmaps", [typeof(BakedBitmap[])]);
        load = AccessTools.MethodDelegate<LoadBitmaps>(method);
        harmony.Patch(method, prefix: new HarmonyMethod(typeof(AtlasImagesPatch), nameof(Prefix)));
        harmony.Patch(AccessTools.Method(typeof(TextureAtlasManager), nameof(TextureAtlasManager.ComposeTextureAtlasses_StageC)),
            prefix: new HarmonyMethod(typeof(AtlasImagesPatch), nameof(StageCPrefix)));
    }

    static bool Prefix(TextureAtlasManager __instance, BakedBitmap[] bitmaps)
    {
        if (inLoop || !MF.Config.SpeedUpAtlasImages) return true;
        Threads.For(Loops, _ =>
        {
            inLoop = true;
            try { load(__instance, bitmaps); }
            finally { inLoop = false; }
        });
        return false;
    }

    static bool StageCPrefix(TextureAtlasManager __instance)
    {
        if (!MF.Config.SpeedUpAtlasImages) return true;
        var atlasses = __instance.Atlasses;
        var positions = __instance.TextureAtlasPositionsByTextureSubId;
        int num = 0;
        foreach (var atlas in atlasses) atlas.PopulateAtlasPositions(positions, num++);
        __instance.UnknownTexturePos = positions[0];

        const int Chunk = 256;
        int chunks = (positions.Length + Chunk - 1) / Chunk;
        Threads.For(chunks, c =>
        {
            var pixelsTmp = new int[4];
            var rnd = new Random(unchecked(Environment.TickCount + c * 7919));
            int from = c * Chunk;
            int to = Math.Min(positions.Length, from + Chunk);
            for (int i = from; i < to; i++)
            {
                var pos = positions[i];
                var atlas = atlasses[pos.atlasNumber];
                float w = pos.x2 - pos.x1;
                float h = pos.y2 - pos.y1;
                pixelsTmp[0] = atlas.GetPixel(pos.x1 + 0.35f * w, pos.y1 + 0.35f * h);
                pixelsTmp[1] = atlas.GetPixel(pos.x1 + 0.65f * w, pos.y1 + 0.35f * h);
                pixelsTmp[2] = atlas.GetPixel(pos.x1 + 0.35f * w, pos.y1 + 0.65f * h);
                pixelsTmp[3] = atlas.GetPixel(pos.x1 + 0.65f * w, pos.y1 + 0.65f * h);
                pos.AvgColor = ColorUtil.ReverseColorBytes(ColorUtil.ColorAverage(pixelsTmp, equalWeight));
                int[] arr = GC.AllocateUninitializedArray<int>(30);
                for (int j = 0; j < arr.Length; j++)
                {
                    int col = 0;
                    for (int k = 0; k < 15; k++)
                    {
                        col = atlas.GetPixel((float)(pos.x1 + rnd.NextDouble() * w), (float)(pos.y1 + rnd.NextDouble() * h));
                        if (((col >> 24) & 0xFF) > 5) break;
                    }
                    arr[j] = col;
                }
                pos.RndColors = arr;
            }
        });

        foreach (var atlas in atlasses) atlas.DisposePixels();
        return false;
    }
}
