using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;

namespace MikeFix;

/// <summary>
/// For each new column, the game follows every cave that starts in the 121 columns around it, to dig the parts that lie
/// in it. Most never come near. Here, each cave is followed once more without digging, and the columns it comes near are
/// remembered. The game's own code then only follows the caves that matter for a column, and digs them as always.
/// </summary>
internal static class CaveReachPatch
{
    static readonly AccessTools.FieldRef<GenPartial, LCGRandom> randOf = AccessTools.FieldRefAccess<GenPartial, LCGRandom>("chunkRand");
    static readonly AccessTools.FieldRef<GenPartial, ICoreServerAPI> apiOf = AccessTools.FieldRefAccess<GenPartial, ICoreServerAPI>("api");
    static readonly AccessTools.FieldRef<GenPartial, int> heightOf = AccessTools.FieldRefAccess<GenPartial, int>("worldheight");
    static readonly AccessTools.FieldRef<GenCaves, IWorldGenBlockAccessor> accessorOf = AccessTools.FieldRefAccess<GenCaves, IWorldGenBlockAccessor>("worldgenBlockAccessor");

    static readonly ConditionalWeakTable<GenCaves, Caves> remembered = new();

    static readonly GameCode code = new("Caves are followed", () =>
    [
        AccessTools.Method(typeof(GenCaves), nameof(GenCaves.GeneratePartial)),
        AccessTools.Method(typeof(GenCaves), "CarveTunnel"),
        AccessTools.Method(typeof(GenCaves), "CarveShaft"),
        AccessTools.Method(typeof(GenCaves), "SetBlocks"),
        AccessTools.PropertyGetter(typeof(GenCaves), "chunkRange"),
    ]);

    public static void Apply(Harmony harmony) =>
        harmony.Patch(AccessTools.Method(typeof(GenCaves), nameof(GenCaves.GeneratePartial)), prefix: new HarmonyMethod(typeof(CaveReachPatch), nameof(Before)));

    static bool Before(GenCaves __instance, int chunkX, int chunkZ, int cdx, int cdz)
    {
        if (!MF.Config.RememberCaves || __instance.GetType() != typeof(GenCaves) || !code.IsUnchanged(apiOf(__instance))) return true;
        var caves = remembered.GetOrCreateValue(__instance);
        // With several generation threads, land that is only looked at ahead is made on another one.
        lock (caves)
        {
            if (caves.Reach(randOf(__instance), heightOf(__instance), chunkX + cdx, chunkZ + cdz, -cdx, -cdz)) return true;
        }
        accessorOf(__instance).BeginColumn(); // the game does this for each of them
        return false;
    }

    internal sealed class Caves
    {
        const int Width = 64;

        struct Column
        {
            public bool Known;
            public int X, Z;
            public long Seed;
            public UInt128 Near;
        }

        readonly Column[] columns = new Column[Width * Width];
        readonly CaveWalk walk = new();
        LCGRandom? rand;
        (int, int, double) settings;

        /// <summary>Whether a cave that starts in column x, z comes near the one that is dx, dz columns away.</summary>
        public bool Reach(LCGRandom rand, int height, int x, int z, int dx, int dz)
        {
            var now = (height, TerraGenConfig.seaLevel, TerraGenConfig.CavesPerChunkColumn);
            // The game makes a new one whenever it sets up generation again.
            if (this.rand != rand || settings != now)
            {
                Array.Clear(columns);
                (this.rand, settings) = (rand, now);
            }
            ref var column = ref columns[(x & (Width - 1)) * Width + (z & (Width - 1))];
            if (!column.Known || column.X != x || column.Z != z || column.Seed != rand.currentSeed)
            {
                column = new Column { Known = true, X = x, Z = z, Seed = rand.currentSeed, Near = walk.From(rand, height, x, z) };
            }
            return CaveWalk.Contains(column.Near, dx, dz);
        }
    }
}

/// <summary>
/// The path of all caves that start in a column, as in GenCaves.GeneratePartial, CarveTunnel and CarveShaft: the same steps
/// with the same random numbers. Where a cave goes depends on nothing but these, so a path is the same for each column it
/// is followed for, except for rounding, which is what the extra block of distance is for.
/// </summary>
internal sealed class CaveWalk
{
    /// <summary>GenCaves.chunkRange: no cave gets further than this many columns.</summary>
    public const int Range = 5;
    const int Side = 2 * Range + 1;
    const double Margin = 1;

    readonly LCGRandom start = new(), steps = new();
    UInt128 near;

    /// <summary>Further away than caves are followed here, the game has to look for itself.</summary>
    public static bool Contains(UInt128 near, int dx, int dz) => Math.Abs(dx) > Range || Math.Abs(dz) > Range || (near >> ((dx + Range) * Side + dz + Range) & 1) != 0;

    public UInt128 From(LCGRandom chunkRand, int worldheight, int x, int z)
    {
        near = 0;
        (start.worldSeed, start.mapGenSeed, start.currentSeed) = (chunkRand.worldSeed, chunkRand.mapGenSeed, chunkRand.currentSeed);
        int caves = ((double)start.NextInt(100) < TerraGenConfig.CavesPerChunkColumn * 100.0) ? 1 : 0;
        int max = 1024 * (worldheight - 20);
        while (caves-- > 0)
        {
            int roll = start.NextInt(max);
            int posX = roll % 32;
            roll /= 32;
            int posZ = roll % 32;
            roll /= 32;
            int posY = roll + 8;
            float horAngle = start.NextFloat() * ((float)Math.PI * 2f);
            float vertAngle = (start.NextFloat() - 0.5f) * 0.25f;
            float horizontalSize = start.NextFloat() * 2f + start.NextFloat();
            float verticalSize = 0.75f + start.NextFloat() * 0.4f;
            roll = start.NextInt(500000000);
            if (roll % 100 < 4)
            {
                horizontalSize = start.NextFloat() * 2f + start.NextFloat() + start.NextFloat();
                verticalSize = 0.25f + start.NextFloat() * 0.2f;
            }
            else if (roll % 100 == 4)
            {
                horizontalSize = 0.75f + start.NextFloat();
                verticalSize = start.NextFloat() * 2f + start.NextFloat();
            }
            roll /= 100;
            bool extraBranchy = posY < TerraGenConfig.seaLevel / 2 && roll % 50 == 0;
            roll /= 50;
            int kind = roll % 1000;
            roll /= 1000;
            bool largeNearLavaLayer = kind % 10 < 3;
            float curviness = roll != 0 ? (kind < 30 ? 0.5f : 0.1f) : 0.035f;
            int length = Range * 32 - 16;
            length -= start.NextInt(length / 4);
            steps.SetWorldSeed(start.NextInt(10000000));
            steps.InitPositionSeed(x, z);
            Tunnel(posX, posY, posZ, horAngle, vertAngle, horizontalSize, verticalSize, 0, length, 0, extraBranchy, curviness, largeNearLavaLayer);
        }
        return near;
    }

    void Digs(double posX, double posZ, float radius)
    {
        double reach = radius * 2f + Margin;
        int fromX = Math.Max(-Range, (int)Math.Floor((posX - reach) / 32)), toX = Math.Min(Range, (int)Math.Floor((posX + reach) / 32));
        int fromZ = Math.Max(-Range, (int)Math.Floor((posZ - reach) / 32)), toZ = Math.Min(Range, (int)Math.Floor((posZ + reach) / 32));
        for (int x = fromX; x <= toX; x++)
        {
            for (int z = fromZ; z <= toZ; z++) near |= UInt128.One << ((x + Range) * Side + z + Range);
        }
    }

    void Tunnel(double posX, double posY, double posZ, float horAngle, float vertAngle, float horizontalSize, float verticalSize, int currentIteration, int maxIterations, int branchLevel, bool extraBranchy = false, float curviness = 0.1f, bool largeNearLavaLayer = false)
    {
        var rand = steps;
        float horTurn = 0f, vertTurn = 0f;
        float widerBy = 0f, thinnerBy = 0f, wider = 0f, flatterBy = 0f;
        float higherBy = 0f, lowerBy = 0f, higher = 0f, lower = 0f;
        float speed = 0.15f, speedUp = 0f;
        int branching = (branchLevel + 1) * (extraBranchy ? 12 : 25);
        while (currentIteration++ < maxIterations)
        {
            float along = (float)currentIteration / (float)maxIterations;
            float horRadius = 1.5f + GameMath.FastSin(along * (float)Math.PI) * horizontalSize + wider;
            horRadius = Math.Min(horRadius, Math.Max(1f, horRadius - flatterBy));
            float vertRadius = 1.5f + GameMath.FastSin(along * (float)Math.PI) * (verticalSize + flatterBy / 4f) + higher;
            vertRadius = Math.Min(vertRadius, Math.Max(0.6f, vertRadius - lower));
            float ahead = GameMath.FastCos(vertAngle);
            float up = GameMath.FastSin(vertAngle);
            if (largeNearLavaLayer)
            {
                float factor = 1f + Math.Max(0f, 1f - (float)Math.Abs(posY - 12.0) / 10f);
                horRadius *= factor;
                vertRadius *= factor;
            }
            if (vertRadius < 1f) vertAngle *= 0.1f;
            posX += (double)(GameMath.FastCos(horAngle) * ahead);
            posY += (double)GameMath.Clamp(up, 0f - vertRadius, vertRadius);
            posZ += (double)(GameMath.FastSin(horAngle) * ahead);
            vertAngle *= 0.8f;
            int roll = rand.NextInt(800000);
            if (roll / 10000 == 0) speedUp = rand.NextFloat() * rand.NextFloat() / 2f;
            int change = roll % 10000;
            if ((change -= 30) <= 0) horAngle = rand.NextFloat() * ((float)Math.PI * 2f);
            else if ((change -= 76) <= 0) horAngle += rand.NextFloat() * (float)Math.PI - (float)Math.PI / 2f;
            else if ((change -= 60) <= 0) widerBy = rand.NextFloat() * rand.NextFloat() * 3.5f;
            else if ((change -= 60) <= 0) thinnerBy = rand.NextFloat() * rand.NextFloat() * 10f;
            else if ((change -= 50) <= 0)
            {
                if (posY < (double)(TerraGenConfig.seaLevel - 10))
                {
                    lowerBy = rand.NextFloat() * rand.NextFloat() * 12f;
                    widerBy = Math.Max(widerBy, rand.NextFloat() * rand.NextFloat() * 3f);
                }
            }
            else if ((change -= 9) <= 0)
            {
                if (posY < (double)(TerraGenConfig.seaLevel - 20)) widerBy = 1f + rand.NextFloat() * rand.NextFloat() * 5f;
            }
            else if ((change -= 9) <= 0) higherBy = 2f + rand.NextFloat() * rand.NextFloat() * 7f;
            else if ((change -= 100) <= 0 && posY < 19.0)
            {
                higherBy = 2f + rand.NextFloat() * rand.NextFloat() * 5f;
                widerBy = 4f + rand.NextFloat() * rand.NextFloat() * 9f;
            }
            speed = Math.Max(0.1f, speed + speedUp * 0.05f);
            speedUp -= 0.02f;
            wider = Math.Max(0f, wider + widerBy * speed);
            widerBy -= 0.45f;
            flatterBy = Math.Max(0f, flatterBy + thinnerBy * speed);
            thinnerBy -= 0.4f;
            higher = Math.Max(0f, higher + higherBy * speed);
            higherBy -= 0.45f;
            lower = Math.Max(0f, lower + lowerBy * speed);
            lowerBy -= 0.4f;
            horAngle += curviness * horTurn;
            vertAngle += curviness * vertTurn;
            vertTurn = 0.9f * vertTurn + rand.NextFloatMinusToPlusOne() * rand.NextFloat() * 3f;
            horTurn = 0.9f * horTurn + rand.NextFloatMinusToPlusOne() * rand.NextFloat();
            if (roll % 140 == 0) horTurn *= rand.NextFloat() * 6f;
            int max = branching + 2 * Math.Max(0, (int)posY - (TerraGenConfig.seaLevel - 20));
            if (branchLevel < 3 && (vertRadius > 1f || horRadius > 1f) && rand.NextInt(max) == 0)
            {
                Tunnel(posX, posY + (double)(higher / 2f), posZ, horAngle + (rand.NextFloat() + rand.NextFloat() - 1f) + (float)Math.PI, vertAngle + (rand.NextFloat() - 0.5f) * (rand.NextFloat() - 0.5f), horizontalSize, verticalSize + higher, currentIteration, maxIterations - (int)((double)rand.NextFloat() * 0.5 * (double)maxIterations), branchLevel + 1);
            }
            if (branchLevel < 1 && horRadius > 3f && posY > 60.0 && rand.NextInt(60) == 0)
            {
                Shaft(posX, posY + (double)(higher / 2f), posZ, horAngle + (rand.NextFloat() + rand.NextFloat() - 1f) + (float)Math.PI, -1.6707964f + 0.2f * rand.NextFloat(), Math.Min(3.5f, horRadius - 1f), verticalSize + higher, currentIteration, maxIterations - (int)((double)rand.NextFloat() * 0.5 * (double)maxIterations) + (int)(posY / 5.0 * (double)(0.5f + 0.5f * rand.NextFloat())));
                branchLevel++;
            }
            if (!(horRadius >= 2f) || roll % 5 != 0) Digs(posX, posZ, horRadius);
        }
    }

    void Shaft(double posX, double posY, double posZ, float horAngle, float vertAngle, float horizontalSize, float verticalSize, int caveCurrentIteration, int maxIterations)
    {
        var rand = steps;
        float vertTurn = 0f;
        int iteration = 0;
        while (iteration++ < maxIterations)
        {
            float along = (float)iteration / (float)maxIterations;
            float horRadius = horizontalSize * (1f - along * 0.33f);
            float vertRadius = horRadius * verticalSize;
            float ahead = GameMath.FastCos(vertAngle);
            float up = GameMath.FastSin(vertAngle);
            if (vertRadius < 1f) vertAngle *= 0.1f;
            posX += (double)(GameMath.FastCos(horAngle) * ahead);
            posY += (double)GameMath.Clamp(up, 0f - vertRadius, vertRadius);
            posZ += (double)(GameMath.FastSin(horAngle) * ahead);
            vertAngle += 0.1f * vertTurn;
            vertTurn = 0.9f * vertTurn + (rand.NextFloat() - rand.NextFloat()) * rand.NextFloat() / 3f;
            if (maxIterations - iteration < 10)
            {
                int tunnels = 3 + rand.NextInt(4);
                for (int i = 0; i < tunnels; i++)
                {
                    Tunnel(posX, posY, posZ, rand.NextFloat() * ((float)Math.PI * 2f), (rand.NextFloat() - 0.5f) * 0.25f, horizontalSize + 1f, verticalSize, caveCurrentIteration, maxIterations, 1);
                }
                break;
            }
            if (rand.NextInt(5) != 0 || !(horRadius >= 2f)) Digs(posX, posZ, horRadius);
        }
    }
}
