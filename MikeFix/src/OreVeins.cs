using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;

namespace MikeFix;

/// <summary>
/// For each new column, the game works out all ore veins that start in the 49 columns around it, and then finds that
/// nearly none of them reach it. The same veins come up again for every neighbour. Here, the veins of a column are
/// worked out once and remembered with their size. Those that reach the new column are placed by the game's own code,
/// with the same random numbers and in the same order; the others would have been left out by the game too.
/// </summary>
internal static class OreVeinsPatch
{
    static readonly AccessTools.FieldRef<GenPartial, LCGRandom> randOf = AccessTools.FieldRefAccess<GenPartial, LCGRandom>("chunkRand");
    static readonly AccessTools.FieldRef<GenPartial, ICoreServerAPI> apiOf = AccessTools.FieldRefAccess<GenPartial, ICoreServerAPI>("api");
    static readonly AccessTools.FieldRef<GenDeposits, BlockPos> posOf = AccessTools.FieldRefAccess<GenDeposits, BlockPos>("tmpPos");
    static readonly AccessTools.FieldRef<GenDeposits, float> chanceOf = AccessTools.FieldRefAccess<GenDeposits, float>("chanceMultiplier");
    static readonly AccessTools.FieldRef<GenDeposits, IBlockAccessor> accessorOf = AccessTools.FieldRefAccess<GenDeposits, IBlockAccessor>("blockAccessor");
    static readonly AccessTools.FieldRef<GenDeposits, Dictionary<BlockPos, DepositVariant>> childrenOf =
        AccessTools.FieldRefAccess<GenDeposits, Dictionary<BlockPos, DepositVariant>>("subDepositsToPlace");

    static readonly ConditionalWeakTable<GenDeposits, Veins> remembered = new();

    /// <summary>What isn't called any more for veins that don't reach a column.</summary>
    static readonly GameCode code = new("Ore veins are worked out", () =>
    [
        AccessTools.Method(typeof(GenDeposits), nameof(GenDeposits.GeneratePartial)),
        AccessTools.Method(typeof(GenDeposits), nameof(GenDeposits.GenDeposit)),
        AccessTools.Method(typeof(DepositVariant), nameof(DepositVariant.GetOreMapFactor)),
        AccessTools.Method(typeof(DiscDepositGenerator), nameof(DiscDepositGenerator.GenDeposit)),
        AccessTools.Method(typeof(AlluvialDepositGenerator), nameof(AlluvialDepositGenerator.GenDeposit)),
        .. AccessTools.GetDeclaredMethods(typeof(NatFloat)).Where(m => m.Name == nameof(NatFloat.nextFloat)),
    ]);

    public static void Apply(Harmony harmony) =>
        harmony.Patch(AccessTools.Method(typeof(GenDeposits), nameof(GenDeposits.GeneratePartial)), prefix: new HarmonyMethod(typeof(OreVeinsPatch), nameof(Before)));

    static bool Before(GenDeposits __instance, IServerChunk[] chunks, int chunkX, int chunkZ, int chunkdX, int chunkdZ)
    {
        if (!MF.Config.RememberOreVeins || __instance.GetType() != typeof(GenDeposits)) return true;
        var api = apiOf(__instance);
        if (!code.IsUnchanged(api)) return true;

        int fromX = chunkX + chunkdX, fromZ = chunkZ + chunkdZ;
        var rand = randOf(__instance);
        var all = remembered.GetOrCreateValue(__instance);
        Column veins;
        // With several generation threads, land that is only looked at ahead is made on another one.
        lock (all) veins = all.Of(__instance.Deposits, rand, api, chanceOf(__instance), fromX, fromZ);

        var depositRand = __instance.depositRand;
        var pos = posOf(__instance);
        ref var children = ref childrenOf(__instance);
        children.Clear();
        foreach (ref readonly var vein in veins.All.AsSpan())
        {
            if (!vein.Reaches(fromX, fromZ, chunkX, chunkZ)) continue;
            pos.Set(fromX * 32 + vein.X, -99, fromZ * 32 + vein.Z);
            depositRand.SetWorldSeed(vein.Seed);
            depositRand.InitPositionSeed(fromX, fromZ);
            __instance.GenDeposit(chunks, chunkX, chunkZ, pos, __instance.Deposits[vein.Deposit]);
        }
        rand.currentSeed = veins.SeedAfter;
        foreach (var (at, deposit) in children)
        {
            depositRand.SetWorldSeed(rand.NextInt(10000000));
            depositRand.InitPositionSeed(fromX, fromZ);
            deposit.GeneratorInst.GenDeposit(accessorOf(__instance), chunks, chunkX, chunkZ, at, ref children);
        }
        return false;
    }

    /// <summary>One vein, seen from the column it starts in.</summary>
    internal readonly record struct Vein(ushort Deposit, byte X, byte Z, int Seed, short RadiusX, short RadiusZ)
    {
        /// <summary>For veins whose size only their own code knows.</summary>
        public const short Anywhere = -1;

        /// <summary>The same question the game's generators ask before they place anything.</summary>
        public bool Reaches(int fromX, int fromZ, int chunkX, int chunkZ)
        {
            if (RadiusX == Anywhere) return true;
            int x = (fromX - chunkX) * 32 + X, z = (fromZ - chunkZ) * 32 + Z;
            return !(x + RadiusX < -6 || z + RadiusZ < -6 || x - RadiusX >= 32 + 6 || z - RadiusZ >= 32 + 6);
        }
    }

    internal sealed class Column
    {
        public int X, Z;
        /// <summary>The state of the random numbers before and after, which also tells one world from another.</summary>
        public long SeedBefore, SeedAfter;
        /// <summary>Those of its region. Not held on to, so that the game can unload it.</summary>
        public WeakReference? OreMaps;
        public int OreMapCount;
        public Vein[] All = [];
    }

    internal sealed class Veins
    {
        /// <summary>Columns are kept by their place in a square this wide, wider than the land being generated at a time.</summary>
        const int Width = 64;

        readonly Column?[] columns = new Column?[Width * Width];
        readonly LCGRandom rolls = new(), sizes = new();
        WeakReference? lastMaps;
        readonly List<Vein> found = [];
        DepositVariant[]? deposits;
        LCGRandom? rand;
        float chance;
        int height;
        bool anyOreMap;

        public Column Of(DepositVariant[] deposits, LCGRandom rand, ICoreServerAPI api, float chance, int x, int z)
        {
            int height = api.WorldManager.MapSizeY;
            // The game makes new ones whenever it sets up generation again.
            if (this.deposits != deposits || this.rand != rand || this.chance != chance || this.height != height)
            {
                Array.Clear(columns);
                (this.deposits, this.rand, this.chance, this.height) = (deposits, rand, chance, height);
                anyOreMap = Array.Exists(deposits, d => d.WithOreMap);
            }

            int regionSize = api.WorldManager.RegionSize;
            var maps = anyOreMap ? api.WorldManager.GetMapRegion(x * 32 / regionSize, z * 32 / regionSize)?.OreMaps : null;
            ref var kept = ref columns[(x & (Width - 1)) * Width + (z & (Width - 1))];
            if (kept is { } column && column.X == x && column.Z == z && column.SeedBefore == rand.currentSeed
                && column.OreMaps?.Target == maps && column.OreMapCount == (maps?.Count ?? 0)) return column;

            column = Find(deposits, rand, chance, height, x, z);
            if (maps != null && lastMaps?.Target != maps) lastMaps = new(maps);
            column.OreMaps = maps == null ? null : lastMaps;
            column.OreMapCount = maps?.Count ?? 0;
            // Without its region, the game takes a column for one without ore. That may be different the next time.
            if (maps != null || !anyOreMap) kept = column;
            return column;
        }

        /// <summary>The first half of GenDeposits.GeneratePartial, with the same steps in the same order.</summary>
        Column Find(DepositVariant[] deposits, LCGRandom chunkRand, float chanceMultiplier, int mapHeight, int x, int z)
        {
            // On a copy: what is remembered must come from nothing but the state it is remembered for.
            var rand = rolls;
            (rand.worldSeed, rand.mapGenSeed, rand.currentSeed) = (chunkRand.worldSeed, chunkRand.mapGenSeed, chunkRand.currentSeed);
            var column = new Column { X = x, Z = z, SeedBefore = rand.currentSeed };
            found.Clear();
            float heightFactor = (float)mapHeight / 256f;
            for (int i = 0; i < deposits.Length; i++)
            {
                var deposit = deposits[i];
                float factor = deposit.WithOreMap ? deposit.GetOreMapFactor(x, z) : 1f;
                float tries = deposit.TriesPerChunk * factor * chanceMultiplier * (deposit.ScaleWithWorldheight ? heightFactor : 1f);
                int count = (int)tries;
                count += ((float)rand.NextInt(100) < 100f * (tries - (float)count)) ? 1 : 0;
                while (count-- > 0)
                {
                    int inX = rand.NextInt(32), inZ = rand.NextInt(32), seed = rand.NextInt(10000000);
                    if (Size(deposit.GeneratorInst, seed, x, z) is not var (radiusX, radiusZ)) continue;
                    found.Add(new Vein((ushort)i, (byte)inX, (byte)inZ, seed, radiusX, radiusZ));
                }
            }
            column.SeedAfter = rand.currentSeed;
            column.All = [.. found];
            return column;
        }

        /// <summary>The size the generator will come to with these random numbers, or null if it won't place anything.</summary>
        internal (short, short)? Size(DepositGeneratorBase? generator, int seed, int x, int z)
        {
            if (RadiusOf(generator) is not { } range) return (Vein.Anywhere, Vein.Anywhere);
            sizes.SetWorldSeed(seed);
            sizes.InitPositionSeed(x, z);
            int radius = Math.Min(64, (int)range.nextFloat(1f, sizes));
            if (radius <= 0) return null;
            float longer = GameMath.Clamp(sizes.NextFloat() - 0.5f, -0.25f, 0.25f);
            return ((short)(radius - (int)((float)radius * longer)), (short)(radius + (int)((float)radius * longer)));
        }

        /// <summary>Only for the game's own generators, which begin by working out their size. Null for all others.</summary>
        static NatFloat? RadiusOf(DepositGeneratorBase? generator)
        {
            var radius = generator switch
            {
                AlluvialDepositGenerator a when a.GetType() == typeof(AlluvialDepositGenerator) => a.Radius,
                DiscDepositGenerator d when d.GetType() is var t && (t == typeof(AnywhereDiscGenerator) || t == typeof(FollowSurfaceDiscGenerator)
                    || t == typeof(FollowSurfaceBelowDiscGenerator) || t == typeof(FollowSealevelDiscGenerator)) => d.Radius,
                _ => null,
            };
            // This kind changes itself when it is asked for a number.
            return radius?.dist == EnumDistribution.DIRAC ? null : radius;
        }
    }
}

/// <summary>
/// The outline of a vein is roughened with noise, which takes most of the time that ore takes. All veins use the same noise,
/// and hundreds of them reach each column, so it is worked out once for each place and remembered while the column is made.
/// Where a place is too far from the middle of the vein whatever the noise is, it isn't asked for at all.
/// </summary>
internal static class OreNoisePatch
{
    struct Place
    {
        public double X, Z, Noise;
    }

    sealed class Memory
    {
        public NormalizedSimplexNoise? Of;
        public readonly Place[] Places = new Place[32 * 32];
    }

    [ThreadStatic] static Memory? memory;
    internal static bool changed;
    static readonly GameMethod code = new(nameof(MikeFixConfig.RememberOreVeins), 
        AccessTools.Method(typeof(DiscDepositGenerator), nameof(DiscDepositGenerator.GenDeposit)),
        AccessTools.Method(typeof(NormalizedSimplexNoise), nameof(NormalizedSimplexNoise.Noise), [typeof(double), typeof(double)]));
    [ThreadStatic] static bool on;

    /// <summary>Asked once per vein, not for each place, of which there are millions.</summary>
    static void Look() => on = MF.Config.RememberOreVeins && code.IsUnchanged;

    static bool Known(NormalizedSimplexNoise? noise) => on && noise?.GetType() == typeof(NormalizedSimplexNoise);

    public static void Apply(Harmony harmony, ILogger? log = null)
    {
        harmony.Patch(AccessTools.Method(typeof(DiscDepositGenerator), nameof(DiscDepositGenerator.GenDeposit)), transpiler: new HarmonyMethod(typeof(OreNoisePatch), nameof(Change)));
        if (!changed) log?.Warning("[MikeFix] The outline of ore veins is worked out by the game alone, because its code is different.");
    }

    /// <summary>In 1.0 - noise * 0.2 - distance, which is below 0 for a place outside. The game's noise is never negative.</summary>
    static bool Outside(double distance, DepositGeneratorBase generator) => distance > 1.0 && Known(generator.DistortNoiseGen);

    public static double Noise(NormalizedSimplexNoise noise, double x, double z)
    {
        if (!Known(noise)) return noise.Noise(x, z);
        var memory = OreNoisePatch.memory ??= new();
        if (memory.Of != noise)
        {
            Array.Fill(memory.Places, new Place { X = double.NaN });
            memory.Of = noise;
        }
        // The game asks for thirds of a block's position. Other numbers only find their place taken more often.
        ref var place = ref memory.Places[((int)(x * 3.0 + 0.5) & 31) * 32 + ((int)(z * 3.0 + 0.5) & 31)];
        if (place.X != x || place.Z != z) place = new Place { X = x, Z = z, Noise = noise.Noise(x, z) };
        return place.Noise;
    }

    /// <summary>If the code isn't what is expected, it stays as it is.</summary>
    internal static IEnumerable<CodeInstruction> Change(IEnumerable<CodeInstruction> instructions)
    {
        var original = instructions.ToList();
        var noise = AccessTools.Method(typeof(NormalizedSimplexNoise), nameof(NormalizedSimplexNoise.Noise), [typeof(double), typeof(double)]);
        int call = original.FindIndex(i => i.Calls(noise));
        int start = call < 0 ? -1 : original.FindLastIndex(call, i => i.opcode == OpCodes.Ldc_R8 && i.operand is 1.0);
        int minus = call < 0 ? -1 : original.FindIndex(call, i => i.opcode == OpCodes.Sub);
        int store = minus < 0 ? -1 : original.FindIndex(minus, i => i.IsStloc());
        int leave = store < 0 ? -1 : original.FindIndex(store, i => i.operand is Label);
        if (start < 0 || leave < 0 || original[store - 1].opcode != OpCodes.Sub || (original[leave].opcode != OpCodes.Blt && original[leave].opcode != OpCodes.Blt_S))
        {
            changed = false;
            return original;
        }
        var result = original.Select(i => new CodeInstruction(i)).ToList();
        result[call] = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(OreNoisePatch), nameof(Noise))).MoveLabelsFrom(result[call]);
        // Between the two subtractions, the game works out the distance.
        var distance = original.GetRange(minus + 1, store - minus - 2).Select(i => new CodeInstruction(i.opcode, i.operand)).ToList();
        distance.Add(new CodeInstruction(OpCodes.Ldarg_0));
        distance.Add(new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(OreNoisePatch), nameof(Outside))));
        distance.Add(new CodeInstruction(OpCodes.Brtrue, original[leave].operand));
        distance[0].MoveLabelsFrom(result[start]);
        result.InsertRange(start, distance);
        result.Insert(0, new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(OreNoisePatch), nameof(Look))).MoveLabelsFrom(result[0]));
        changed = true;
        return result;
    }
}
