using System;
using System.Collections.Generic;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.Common;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;

namespace MikeFix;

/// <summary>
/// A cave is dug as a row of balls. For each ball, the game goes through a box that is higher than the ball, twice, and works
/// out for every block whether it is inside. Here, only the blocks that may be inside are looked at, with the game's own
/// test, and water is only looked for in chunks that have any.
/// </summary>
internal static class CaveDiggingPatch
{
    static readonly AccessTools.FieldRef<GenPartial, ICoreServerAPI> apiOf = AccessTools.FieldRefAccess<GenPartial, ICoreServerAPI>("api");
    static readonly AccessTools.FieldRef<GenPartial, int> heightOf = AccessTools.FieldRefAccess<GenPartial, int>("worldheight");
    static readonly AccessTools.FieldRef<GenCaves, IWorldGenBlockAccessor> accessorOf = AccessTools.FieldRefAccess<GenCaves, IWorldGenBlockAccessor>("worldgenBlockAccessor");
    static readonly AccessTools.FieldRef<GenCaves, NormalizedSimplexNoise> basaltOf = AccessTools.FieldRefAccess<GenCaves, NormalizedSimplexNoise>("basaltNoise");
    static readonly System.Func<GenCaves, int, int, int> geologicActivity =
        AccessTools.MethodDelegate<System.Func<GenCaves, int, int, int>>(AccessTools.Method(typeof(GenCaves), "getGeologicActivity"));

    static readonly GameCode code = new("Caves are dug", () => [AccessTools.Method(typeof(GenCaves), "SetBlocks"), AccessTools.Method(typeof(GenCaves), "getGeologicActivity"), AccessTools.Method(typeof(ChunkData), nameof(ChunkData.GetFluid))]);

    public static void Apply(Harmony harmony) =>
        harmony.Patch(AccessTools.Method(typeof(GenCaves), "SetBlocks"), prefix: new HarmonyMethod(typeof(CaveDiggingPatch), nameof(Before)));

    static bool Before(GenCaves __instance, IServerChunk[] chunks, float horRadius, float vertRadius, double centerX, double centerY, double centerZ,
        ushort[] terrainheightmap, ushort[] rainheightmap, int chunkX, int chunkZ, bool genHotSpring, ref bool __result)
    {
        if (!MF.Config.RememberCaves || !code.IsUnchanged(apiOf(__instance))) return true;
        // A ball beside the chunk digs nothing. The game's callers don't look at the result.
        if (!genHotSpring && (centerX + horRadius < -0.1 || centerX - horRadius > 31.1 || centerZ + horRadius < -0.1 || centerZ - horRadius > 31.1))
        {
            __result = true;
            return false;
        }
        __result = Dig(__instance, chunks, horRadius, vertRadius, centerX, centerY, centerZ, terrainheightmap, rainheightmap, chunkX, chunkZ, genHotSpring);
        return false;
    }

    /// <summary>
    /// The heights at which a block may be inside, with one to spare on both sides for rounding. The part of the test for x
    /// and z must have left room for the height, and distort is the most that is added to the square of the radius upwards.
    /// </summary>
    static (int From, int To) Heights(double sides, double center, double radiusSquared, double distort, int from, int to)
    {
        double room = 1.0 - sides;
        return (Math.Max(from, (int)Math.Floor(center - Math.Sqrt(room * radiusSquared) - 1.0)),
            Math.Min(to, (int)Math.Ceiling(center + Math.Sqrt(room * (radiusSquared + distort)) + 1.0)));
    }

    internal static bool Dig(GenCaves caves, IServerChunk[] chunks, float horRadius, float vertRadius, double centerX, double centerY, double centerZ,
        ushort[] terrainheightmap, ushort[] rainheightmap, int chunkX, int chunkZ, bool genHotSpring)
    {
        var mapChunk = chunks[0].MapChunk;
        int worldheight = heightOf(caves);
        horRadius++;
        vertRadius += 2f;
        int fromX = (int)GameMath.Clamp(centerX - (double)horRadius, 0.0, 31.0);
        int toX = (int)GameMath.Clamp(centerX + (double)horRadius + 1.0, 0.0, 31.0);
        int fromY = (int)GameMath.Clamp(centerY - (double)(vertRadius * 0.7f), 1.0, worldheight - 1);
        int toY = (int)GameMath.Clamp(centerY + (double)vertRadius + 1.0, 1.0, worldheight - 1);
        int fromZ = (int)GameMath.Clamp(centerZ - (double)horRadius, 0.0, 31.0);
        int toZ = (int)GameMath.Clamp(centerZ + (double)horRadius + 1.0, 0.0, 31.0);
        double horSquared = horRadius * horRadius;
        double vertSquared = vertRadius * vertRadius;
        double distortBy = GameMath.Clamp((double)vertRadius / 4.0, 0.0, 0.1);
        int highest = Math.Min(toY + 10, worldheight - 1);
        var blocks = apiOf(caves).World.Blocks;
        ulong liquid = Liquid(chunks, blocks, fromY >> 5, highest >> 5);
        if (liquid != 0)
        {
            for (int x = fromX; x <= toX; x++)
            {
                double partX = ((double)x - centerX) * ((double)x - centerX) / horSquared;
                for (int z = fromZ; z <= toZ; z++)
                {
                    double partZ = ((double)z - centerZ) * ((double)z - centerZ) / horSquared;
                    if (partX + partZ > 1.0) continue;
                    double distort = (double)(mapChunk.CaveHeightDistort[z * 32 + x] - 127) * distortBy;
                    var (from, to) = Heights(partX + partZ, centerY, vertSquared, distort * distort, fromY, highest);
                    for (int y = from; y <= to; y++)
                    {
                        if ((liquid >> (y >> 5) & 1) == 0) continue;
                        double up = (double)y - centerY;
                        double more = up > 0.0 ? distort * distort : 0.0;
                        double partY = up * up / (vertSquared + more);
                        if (partX + partY + partZ > 1.0) continue;
                        if (StopsCaves(blocks[chunks[y / 32].Data.GetFluid((y % 32 * 32 + z) * 32 + x)])) return false;
                    }
                }
            }
        }
        // Not the numbers from before: adding and taking away again may round them.
        horRadius--;
        vertRadius -= 2f;
        fromX = (int)GameMath.Clamp(centerX - (double)horRadius, 0.0, 31.0);
        toX = (int)GameMath.Clamp(centerX + (double)horRadius + 1.0, 0.0, 31.0);
        fromZ = (int)GameMath.Clamp(centerZ - (double)horRadius, 0.0, 31.0);
        toZ = (int)GameMath.Clamp(centerZ + (double)horRadius + 1.0, 0.0, 31.0);
        fromY = (int)GameMath.Clamp(centerY - (double)(vertRadius * 0.7f), 1.0, worldheight - 1);
        toY = (int)GameMath.Clamp(centerY + (double)vertRadius + 1.0, 1.0, worldheight - 1);
        horSquared = horRadius * horRadius;
        vertSquared = vertRadius * vertRadius;
        int activity = genHotSpring || fromY <= 11 ? geologicActivity(caves, chunkX * 32 + (int)centerX, chunkZ * 32 + (int)centerZ) : 0;
        genHotSpring &= activity > 128;
        if (genHotSpring && centerX >= 0.0 && centerX < 32.0 && centerZ >= 0.0 && centerZ < 32.0)
        {
            var springs = mapChunk.GetModdata<Dictionary<Vec3i, HotSpringGenData>>("hotspringlocations") ?? new Dictionary<Vec3i, HotSpringGenData>();
            springs[new Vec3i((int)centerX, (int)centerY, (int)centerZ)] = new HotSpringGenData { horRadius = horRadius };
            mapChunk.SetModdata("hotspringlocations", springs);
        }
        int lavaHeight = activity * 16 / 128;
        highest = Math.Min(toY + 10, worldheight - 1);
        for (int x = fromX; x <= toX; x++)
        {
            double partX = ((double)x - centerX) * ((double)x - centerX) / horSquared;
            for (int z = fromZ; z <= toZ; z++)
            {
                double partZ = ((double)z - centerZ) * ((double)z - centerZ) / horSquared;
                int column = z * 32 + x;
                if (partX + partZ > 1.0)
                {
                    LowerSurface(chunks, column, terrainheightmap, rainheightmap);
                    continue;
                }
                double distort = (double)(mapChunk.CaveHeightDistort[column] - 127) * distortBy;
                int surface = terrainheightmap[column];
                var (from, to) = Heights(partX + partZ, centerY, vertSquared, distort * distort, fromY, highest);
                IChunkBlocks? data = null;
                int dataY = -1;
                for (int y = to; y >= from; y--)
                {
                    double up = (double)y - centerY;
                    double more = up > 0.0 ? distort * distort * Math.Min(1.0, (double)Math.Abs(y - surface) / 10.0) : 0.0;
                    double partY = up * up / (vertSquared + more);
                    if (partX + partY + partZ > 1.0) continue;
                    if (dataY != y >> 5) data = chunks[dataY = y >> 5].Data;
                    int index = (y % 32 * 32 + z) * 32 + x;
                    if (y > 11) data!.SetBlockAir(index);
                    else DigDeep(caves, data!, index, chunkX * 32 + x, y, chunkZ * 32 + z, lavaHeight);
                }
                LowerSurface(chunks, column, terrainheightmap, rainheightmap);
            }
        }
        return true;
    }

    /// <summary>If the ground itself is gone, the next block below is the surface. The game also looks at the corners of the box around a ball.</summary>
    static void LowerSurface(IServerChunk[] chunks, int column, ushort[] terrainheightmap, ushort[] rainheightmap)
    {
        int surface = terrainheightmap[column], rain = rainheightmap[column];
        while (surface > 0 && chunks[surface / 32].Data[surface % 32 * 1024 + column] == 0)
        {
            surface--;
            if (rain > TerraGenConfig.seaLevel) rain--;
        }
        (terrainheightmap[column], rainheightmap[column]) = ((ushort)surface, (ushort)rain);
    }

    /// <summary>Down here, there is lava or basalt on the ground.</summary>
    static void DigDeep(GenCaves caves, IChunkBlocks data, int index, int x, int y, int z, int lavaHeight)
    {
        var config = caves.gcfg;
        if (y == 11 && basaltOf(caves).Noise(x, z) > 0.65)
        {
            data[index] = config.basaltBlockId;
            return;
        }
        data[index] = 0;
        if (y > lavaHeight) data[index] = config.basaltBlockId;
        else
        {
            data.SetFluid(index, config.lavaBlockId);
            if (y == 11) accessorOf(caves).ScheduleBlockLightUpdate(new BlockPos(x, y, z), caves.airBlockId, config.lavaBlockId);
        }
    }

    /// <summary>Caves run through lava, but not through other liquids.</summary>
    static bool StopsCaves(Block block) => block.LiquidCode != null && block.LiquidCode != "lava";

    /// <summary>One bit for each of these chunks that may have a liquid in it that stops caves.</summary>
    static ulong Liquid(IServerChunk[] chunks, IList<Block> blocks, int from, int to)
    {
        ulong found = 0;
        for (int y = from; y <= to; y++)
        {
            bool any = false;
            if (y > 63 || chunks[y].Data is not ChunkData data) return ulong.MaxValue; // look everywhere
            if (data.fluidsLayer is { palette: { } palette } layer)
            {
                int count = Math.Min(layer.paletteCount, palette.Length);
                for (int i = 0; i < count && !any; i++) any = StopsCaves(blocks[palette[i]]);
            }
            if (any) found |= 1UL << y;
        }
        return found;
    }
}
