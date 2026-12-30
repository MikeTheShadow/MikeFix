using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;
using Xunit;

namespace MikeFix.Tests;

/// <summary>
/// Terra Prety itself isn't here, so its arithmetic is written down once more, in the plainest way and in its order, and ours has to give the same to the last bit.
/// </summary>
[Collection("config")]
public sealed class TerraPretyMapsTests : IDisposable
{
    readonly MikeFixConfig configBefore = MF.Config;

    public TerraPretyMapsTests() => MF.Config = new MikeFixConfig { SpeedUpTerraPretyMaps = true };

    public void Dispose() => MF.Config = configBefore;

    static void Same(double expected, double ours, string where) =>
        Assert.True(BitConverter.DoubleToInt64Bits(expected) == BitConverter.DoubleToInt64Bits(ours), $"{where}: {expected:R} in the mod, {ours:R} here");

    // The small pieces

    static double PlainRemap(double baseValue, double[]? keys, double[]? thresholds)
    {
        if (keys == null || thresholds == null || keys.Length != thresholds.Length) return baseValue;
        int count = keys.Length;
        double lastKey = 0.0, lastThreshold = 0.0;
        for (int i = 0; i < count + 1; i++)
        {
            double key = (i < count) ? keys[i] : 1.0;
            double threshold = (i < count) ? thresholds[i] : 1.0;
            if (key > baseValue)
            {
                double part = (baseValue - lastKey) / (key - lastKey);
                return GameMath.Lerp(lastThreshold, threshold, part);
            }
            lastKey = key;
            lastThreshold = threshold;
        }
        return lastThreshold;
    }

    [Fact]
    public void Remapping_is_the_same()
    {
        var random = new Random(1);
        var curves = new List<(double[]? Keys, double[]? Values)>
        {
            ([0.27, 0.29, 0.3, 0.31, 0.4, 0.75, 0.77, 0.79, 1.0], [0.0, 0.075, 0.0, 0.1, 1.0, 0.0, 0.075, 0.0, 0.0]),
            ([0.0, 0.05, 0.33333, 1.0], [1.0, 0.9, 0.0, 0.0]), ([0.0], [0.0]), ([], []), (null, null), ([0.5], null), ([0.5, 0.6], [0.5]),
        };
        for (int i = 0; i < 20; i++) curves.Add(([.. Enumerable.Range(0, 6).Select(_ => random.NextDouble()).Order()], [.. Enumerable.Range(0, 6).Select(_ => random.NextDouble() * 2 - 0.5)]));
        foreach (var (keys, values) in curves)
        {
            double[] asked = [.. Enumerable.Range(0, 500).Select(_ => random.NextDouble() * 1.4 - 0.2), .. keys ?? [], 0.0, 1.0, double.NaN];
            foreach (double value in asked) Same(PlainRemap(value, keys, values), TerraPretyMath.Remap(value, keys, values), $"{value}");
        }
        Assert.True(TerraPretyMath.IsFinite([0.5], [1.0]));
        Assert.False(TerraPretyMath.IsFinite([0.5], [double.NaN]));
        Assert.False(TerraPretyMath.IsFinite([0.5, 1.0], [1.0]));
        Assert.False(TerraPretyMath.IsFinite(null, null));
    }

    /// <summary>With the game's own random numbers, which it keeps in the noise.</summary>
    sealed class PlainMidpoint(long seed, double scale, float chance) : NoiseBase(seed)
    {
        public double At(int unscaledX, int unscaledZ)
        {
            double x = (double)unscaledX / scale;
            double z = (double)unscaledZ / scale;
            int cellX = (int)x;
            int cellZ = (int)z;
            InitPositionSeed(cellX, cellZ);
            if ((double)chance < (double)NextInt(10000) / 10000.0) return -1.0;
            double inX = x - (double)cellX;
            double inZ = z - (double)cellZ;
            return (double)GameMath.Sqrt((inX - 0.5) * (inX - 0.5) + (inZ - 0.5) * (inZ - 0.5)) / 1.4142135623730951;
        }
    }

    static long MapSeed(NoiseBase noise) => (long)AccessTools.Field(typeof(NoiseBase), "mapGenSeed").GetValue(noise)!;

    [Fact]
    public void Random_numbers_are_those_of_the_game()
    {
        Assert.True(LandformLayer.SeedsAreTheSame());
        var random = new Random(2);
        for (int i = 0; i < 2000; i++)
        {
            var game = new PlainMidpoint(random.NextInt64(long.MinValue, long.MaxValue), 1, 1);
            int x = random.Next(int.MinValue, int.MaxValue), z = random.Next(int.MinValue, int.MaxValue);
            long mapSeed = MapSeed(game), seed = TerraPretyMath.SeedAt(mapSeed, x, z);
            game.InitPositionSeed(x, z);
            foreach (int max in new[] { 10000, 101, 7, 10000 }) Assert.Equal(game.NextInt(max), TerraPretyMath.NextInt(ref seed, mapSeed, max));
        }
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(0.4f)]
    [InlineData(0f)]
    public void Middles_of_the_land_are_the_same_on_all_threads(float chance)
    {
        const double Scale = 22.4;
        var game = new PlainMidpoint(987654321, Scale, chance);
        long mapSeed = MapSeed(game);
        var ours = new double[200 * 200];
        Threads.For(200, j =>
        {
            for (int i = 0; i < 200; i++) ours[j * 200 + i] = TerraPretyMath.MidpointAt(mapSeed, Scale, chance, i * 3 - 200, 32000 + j);
        });
        for (int at = 0; at < ours.Length; at++) Same(game.At(at % 200 * 3 - 200, 32000 + at / 200), ours[at], $"{at}");
        Assert.Equal(chance < 1f, ours.Contains(-1.0));
    }

    // The landforms

    sealed class PlainClimate() : NoiseClimate(1)
    {
        readonly int thread = Environment.CurrentManagedThreadId;
        public int Asked;
        public bool OtherThread;
        public override int GetClimateAt(int posX, int posZ) => throw new NotSupportedException();
        public override int GetLerpedClimateAt(double posX, double posZ, int[] climateCache, int sizeX) => throw new NotSupportedException();
        public override int GetLerpedClimateAt(double posX, double posZ)
        {
            Asked++;
            OtherThread |= Environment.CurrentManagedThreadId != thread;
            return ((int)posX * 37 & 0xFF) << 16 | ((int)posZ * 53 & 0xFF) << 8;
        }
    }

    static NormalizedSimplexNoise Noise(int octaves, double scale, long seed) => NormalizedSimplexNoise.FromDefaultOctaves(octaves, 1 / scale, 0.9, seed);

    static LandformRegion.Choice[] Choices(Random random)
    {
        const int Count = 14;
        int next = Count;
        LandformVariant One(int index) => new()
        {
            index = index, Weight = index == 0 ? 0 : random.NextDouble() * 10, UseClimateMap = random.Next(3) == 0, MinRain = random.Next(100), MaxRain = 100 + random.Next(156),
            MinTemp = random.Next(-20, 5), MaxTemp = 5 + random.Next(30), Chance = random.NextSingle() * 0.4f,
        };
        return [.. Enumerable.Range(0, Count).Select(i =>
        {
            var landform = One(i);
            if (i % 3 == 1) landform.Mutations = [.. Enumerable.Range(0, 3).Select(_ => One(next++))];
            if (i == 5) landform.Mutations = null!;
            double low = random.NextDouble() * 0.6;
            return new LandformRegion.Choice { Landform = landform, Weight = landform.Weight, MinHeight = low, MaxHeight = low + 0.1 + random.NextDouble() * 0.3 };
        })];
    }

    static LandformRegion Region(int seed, NoiseClimate climate, System.Func<int, int, double> position, LandformRegion.ForcedPoint[] forced, double[]? rangeKeys, double[]? rangeValues) => new()
    {
        Climate = climate, WobbleX = Noise(2, 32, seed + 2), WobbleZ = Noise(2, 32, seed + 1231296), Wobble = 24f,
        RangeWobbleX = Noise(3, 160, seed + 7411), RangeWobbleZ = Noise(3, 160, seed + 7433), RangeWobble = 64f,
        InlandRange = (x, z) => Math.Abs(Math.Sin(x * 0.11 + z * 0.07)), PositionInContinent = position,
        InlandAperture = Noise(1, 60, seed + 5101), InlandThreshold = 0.25f, InlandSharpness = 0.1f, CoastalAperture = Noise(1, 40, seed + 5119), CoastalThreshold = 0.6f, CoastalSharpness = 0.1f,
        BandPosition = 0.125, BandWidth = 0.3, RangeKeys = rangeKeys, RangeValues = rangeValues, RangeIsFinite = TerraPretyMath.IsFinite(rangeKeys, rangeValues), FadeStart = 0.1, FadeEnd = 0.7,
        CoastKeys = [0.0, 0.075, 0.1125, 0.1375, 0.285, 0.3, 0.4, 0.75, 0.8, 0.95, 1.0], CoastValues = [0.8, 0.6, 0.5, 0.0, 0.9, 0.9, 0.8, 0.9, 0.6, 0.0, 0.0], CoastHeight = 0.05, CoastMin = 0.0, CoastFull = 1.0,
        HeightNoise = Noise(1, 24, seed + 53247), MidSeed = MapSeed(new PlainMidpoint(seed + 53247, 22.4, 0.7f)), MidScale = 22.4, MidChance = 0.7f, MidKeys = [0.0, 0.05, 0.33333, 1.0], MidValues = [1.0, 0.9, 0.0, 0.0],
        MidHeight = 0.3f, LowThreshold = 0.3f, LowSmoothing = 0.1f, MountainHeight = 1f, ForcedReach = 6f, Forced = forced,
        Choices = Choices(new Random(seed)), Fallback = 3, Scale = 22.4f, Seed = seed * 6364136223846793005L + 99,
    };

    /// <summary>The mod's way: everything anew for every place, one after the other, in its order.</summary>
    static int[][] Plainly(LandformRegion r, int xCoord, int zCoord, int sizeX, int sizeZ)
    {
        var maps = new[] { new int[sizeX * sizeZ], new int[sizeX * sizeZ], new int[sizeX * sizeZ], new int[sizeX * sizeZ] };
        var midpoint = new PlainMidpoint(0, r.MidScale, r.MidChance);
        AccessTools.Field(typeof(NoiseBase), "mapGenSeed").SetValue(midpoint, r.MidSeed);
        for (int i = 0; i < sizeX; i++)
        {
            for (int j = 0; j < sizeZ; j++)
            {
                int wobbleX = (int)((double)r.Wobble * r.WobbleX.Noise((double)(xCoord + i), (double)(zCoord + j)) * 1.2000000476837158);
                int wobbleZ = (int)((double)r.Wobble * r.WobbleZ.Noise((double)(xCoord + i), (double)(zCoord + j)) * 1.2000000476837158);
                int x = xCoord + i + wobbleX, z = zCoord + j + wobbleZ;
                int climate = r.Climate.GetLerpedClimateAt((double)(x / TerraGenConfig.climateMapScale), (double)(z / TerraGenConfig.climateMapScale));
                int rain = (climate >> 8) & 0xFF, temp = Climate.GetScaledAdjustedTemperature((climate >> 16) & 0xFF, 0);
                double opacity = Mask(xCoord + i, zCoord + j);
                (double height, double forced) = Lowered(x, z);
                double range = opacity - forced;
                if (range > 0.0) height = Math.Max(height, GameMath.Lerp(height, (double)r.MountainHeight, range));
                int at = j * sizeX + i;
                maps[1][at] = (int)(height * 10000.0);
                maps[2][at] = (int)(GameMath.Clamp(opacity, 0.0, 1.0) * 255.0);
                maps[3][at] = range > 0.5 ? (int)((range - 0.5) * -128.0) : 0;
                maps[0][at] = Landform(x, z, height, temp, rain);
            }
        }
        return maps;

        double Position(int x, int z) => r.PositionInContinent(x * TerraGenConfig.landformMapScale / TerraGenConfig.oceanMapScale, z * TerraGenConfig.landformMapScale / TerraGenConfig.oceanMapScale);

        double Aperture(double noise, double threshold, double sharpness)
        {
            double part = GameMath.Clamp((noise - (threshold - sharpness)) / (2.0 * sharpness), 0.0, 1.0);
            return part * part * (3.0 - 2.0 * part);
        }

        double Mask(int x, int z)
        {
            int farX = x + (int)((double)r.RangeWobble * r.RangeWobbleX.Noise((double)x, (double)z)), farZ = z + (int)((double)r.RangeWobble * r.RangeWobbleZ.Noise((double)x, (double)z));
            double near = 1.0 - Math.Abs(Position(farX, farZ) - r.BandPosition) / r.BandWidth;
            double coastal = near <= 0.0 ? 0.0 : PlainRemap(near, r.RangeKeys, r.RangeValues);
            double fade = 1.0 - GameMath.Clamp((Position(x, z) - r.FadeStart) / (r.FadeEnd - r.FadeStart), 0.0, 1.0);
            return Math.Max(r.InlandRange(farX, farZ) * Aperture(r.InlandAperture.Noise((double)x, (double)z), r.InlandThreshold, r.InlandSharpness),
                coastal * Aperture(r.CoastalAperture.Noise((double)x, (double)z), r.CoastalThreshold, r.CoastalSharpness)) * fade;
        }

        (double, double) Lowered(int x, int z)
        {
            var (height, forced) = Height(x, z);
            if (height <= r.CoastHeight) return (height, forced);
            double much = Math.Clamp((PlainRemap(Position(x, z), r.CoastKeys, r.CoastValues) - r.CoastMin) / (r.CoastFull - r.CoastMin), 0.0, 1.0) - forced;
            return much <= 0.0 ? (height, forced) : (GameMath.Lerp(height, r.CoastHeight, much), forced);
        }

        (double, double) Height(int x, int z)
        {
            LandformRegion.ForcedPoint? found = null;
            int least = int.MaxValue;
            foreach (var point in r.Forced)
            {
                if (point.X == x && point.Z == z) return (point.Height, 1.0);
                int reach = (int)(r.ForcedReach * (float)point.Radius);
                reach += reach / 2;
                if (x > point.X - reach && x < point.X + reach && z > point.Z - reach && z < point.Z + reach)
                {
                    int distance = (int)Math.Sqrt((point.X - x) * (point.X - x) + (point.Z - z) * (point.Z - z));
                    if (distance < least) (least, found) = (distance, point);
                }
            }
            double noise = r.HeightNoise.Noise((double)x, (double)z), height = noise;
            float low = r.LowThreshold - r.LowSmoothing;
            if (height >= (double)low && midpoint.At(x, z) >= 0.0)
            {
                double middle = PlainRemap(midpoint.At(x, z), r.MidKeys, r.MidValues);
                float high = r.LowThreshold + r.LowSmoothing;
                if (height <= (double)high) middle = GameMath.Lerp(0.0, middle, (height - (double)low) / (double)(high - low));
                height = GameMath.Lerp(noise, (double)r.MidHeight, middle);
            }
            if (found is not { } one) return (height, 0.0);
            int radius = (int)(r.ForcedReach * (float)one.Radius);
            float square = MathF.Pow(radius / 2, 2f);
            double much = Math.Exp(0.0 - (Math.Pow(one.X - x, 2.0) / (double)(2f * square) + Math.Pow(one.Z - z, 2.0) / (double)(2f * square)));
            return (GameMath.Lerp(height, one.Height, much), much);
        }

        bool Suits(LandformVariant landform, int temp, int rain) => rain >= landform.MinRain && rain <= landform.MaxRain && temp >= landform.MinTemp && temp <= landform.MaxTemp;

        int Landform(int x, int z, double height, int temp, int rain)
        {
            var weights = r.Choices.Select(c => height < c.MinHeight || height > c.MaxHeight || c.Landform.UseClimateMap && !Suits(c.Landform, temp, rain) ? 0.0 : c.Weight).ToArray();
            double sum = 0.0;
            foreach (double weight in weights) sum += weight;
            int parent = r.Fallback;
            if (sum > 0.0)
            {
                long seed = TerraPretyMath.SeedAt(r.Seed, (int)((float)x / r.Scale), (int)((float)z / r.Scale));
                double roll = sum * (double)TerraPretyMath.NextInt(ref seed, r.Seed, 10000) / 10000.0;
                for (parent = 0; parent < weights.Length - 1; parent++)
                {
                    roll -= weights[parent];
                    if (roll <= 0.0) break;
                }
            }
            if (r.Choices[parent].Landform.Mutations is not { Length: > 0 } mutations) return parent;
            long other = TerraPretyMath.SeedAt(r.Seed, x / 2, z / 2);
            float chance = (float)TerraPretyMath.NextInt(ref other, r.Seed, 101) / 100f;
            foreach (var mutation in mutations)
            {
                if (mutation.UseClimateMap && !Suits(mutation, temp, rain)) continue;
                chance -= mutation.Chance;
                if (chance <= 0f) return mutation.index;
            }
            return parent;
        }
    }

    [Theory]
    [InlineData(1, 32000, 31968, 40, 40, true)]
    [InlineData(2, -20, -17, 40, 40, true)]
    [InlineData(3, 5000, 70, 33, 21, true)]
    [InlineData(4, 100, 200, 1, 1, true)]
    [InlineData(5, 900, 1200, 40, 40, false)]
    public void Landform_maps_are_the_same(int seed, int x, int z, int sizeX, int sizeZ, bool finite)
    {
        var asked = new ConcurrentDictionary<(int, int), int>();
        static double Position(int x, int z) => (Math.Sin(x * 0.31) + Math.Cos(z * 0.23) + 2.0) / 4.0;
        LandformRegion.ForcedPoint[] forced = [new(x + 12, z + 20, 1, 0.5), new(x + 25, z + 25, 2, 0.1), new(x + 9000, z, 6, 0.9)];
        // Without a curve, the band itself counts, and then it is needed everywhere.
        double[]? keys = finite ? [0.0, 1.0] : null, values = finite ? [0.0, 1.0] : null;
        var expected = Plainly(Region(seed, new PlainClimate(), Position, forced, keys, values), x, z, sizeX, sizeZ);

        var climate = new PlainClimate();
        var region = Region(seed, climate, (ox, oz) =>
        {
            asked.AddOrUpdate((ox, oz), 1, (_, before) => before + 1);
            return Position(ox, oz);
        }, forced, keys, values);
        Assert.True(region.LookAround(x, z, sizeX, sizeZ));
        int[] heights = new int[sizeX * sizeZ], ranges = new int[sizeX * sizeZ], uplifts = new int[sizeX * sizeZ];
        var landforms = region.Make(heights, ranges, uplifts);
        Assert.Equal(expected[1], heights);
        Assert.Equal(expected[2], ranges);
        Assert.Equal(expected[3], uplifts);
        Assert.Equal(expected[0], landforms);
        Assert.All(asked.Values, times => Assert.Equal(1, times));
        Assert.False(climate.OtherThread);
        Assert.InRange(climate.Asked, 1, 40);
        if (landforms.Length > 1000) Assert.True(landforms.Distinct().Count() > 2 && ranges.Distinct().Count() > 4 && uplifts.Distinct().Count() > 1, "too much alike to say anything");
    }

    // The coasts

    static readonly double[] warpStrength = [55.0, 40.0, 30.0, 10.0], warpFrequency = [0.2, 0.4, 0.8, 1.5384615384615383];

    static CoastRegion Coast(int seed, int least, int sizeX, int sizeZ)
    {
        var random = new Random(seed);
        const int Count = 40, Sea = 110, Size = 40;
        var ocean = new int[sizeX * sizeZ];
        for (int i = 0; i < ocean.Length; i++) ocean[i] = random.Next(4) == 0 ? 0 : random.Next(256);
        return new()
        {
            StartX = 32000 + seed * 32, StartZ = 31000 - seed * 32, SizeX = sizeX, SizeZ = sizeZ, Least = least, Enough = 30, Sea = Sea, Octaves = 9, Count = Count, OceanFactor = 0.33333f, Wide = 2f,
            Landforms = [.. Enumerable.Range(0, Count).Select(_ => new LandformVariant
            {
                TerrainOctaves = [.. Enumerable.Range(0, 9).Select(_ => random.Next(4) == 0 ? 0.0 : random.NextDouble())], TerrainOctaveThresholds = [.. Enumerable.Range(0, 11).Select(_ => random.Next(2) * random.NextDouble() * 0.4)],
            })],
            Near = new LerpedWeightedIndex2DMap([.. Enumerable.Range(0, Size * Size).Select(_ => random.Next(Count))], Size, 1, 4, 4),
            Curves = [.. Enumerable.Range(0, Count).Select(_ => (Low: 60 + random.Next(60), Wide: 10 + random.Next(80))).Select(c => Enumerable.Range(0, 256).Select(y => Math.Clamp((float)(y - c.Low) / c.Wide, 0f, 1f)).ToArray())],
            Noise = NewNormalizedSimplexFractalNoise.FromDefaultOctaves(9, 0.00030618621784789723, 0.9, seed), WarpX = new SimplexNoise(warpStrength, warpFrequency, seed + 9876), WarpZ = new SimplexNoise(warpStrength, warpFrequency, seed + 9878),
            Ocean = ocean, Settled = [.. ocean.Select(o => o < least)], Wet = new bool[ocean.Length], Kinds = new CoastRegion.Kind[ocean.Length],
        };
    }

    static (double[] Amplitudes, double[] Thresholds) Octaves(CoastRegion r, float x, float z)
    {
        var weights = r.Near.WeightsAt(x, z, new float[r.Count]);
        double[] amplitudes = new double[r.Octaves], thresholds = new double[r.Octaves];
        for (int k = 0; k < r.Octaves; k++)
        {
            for (int i = 0; i < weights.Length; i++)
            {
                if (weights[i] == 0f) continue;
                amplitudes[k] += r.Landforms[i].TerrainOctaves[k] * (double)weights[i];
                thresholds[k] += r.Landforms[i].TerrainOctaveThresholds[k] * (double)weights[i];
            }
        }
        return (amplitudes, thresholds);
    }

    /// <summary>One place the mod's way, with the game's own noise.</summary>
    static (bool Air, bool Wet) Plainly(CoastRegion r, int j, int k)
    {
        int scale = TerraGenConfig.landformMapScale, half = scale / 2;
        float x = (float)(j / 2) * r.Wide, z = (float)(k / 2) * r.Wide, more = r.Wide / 2f;
        int blockX = r.StartX * scale + j * scale + half, blockZ = r.StartZ * scale + k * scale + half;
        SimplexNoise.NoiseFairWarpVector(r.WarpX, r.WarpZ, (double)blockX / 400.0, (double)blockZ / 400.0, out double warpX, out double warpZ);
        (warpX, warpZ) = (warpX * 4.0, warpZ * 4.0);
        double length = warpX * warpX + warpZ * warpZ, least = 40.0 * 40.0, most = 763.6753236814714 * 763.6753236814714;
        if (length <= least) (warpX, warpZ) = (0.0, 0.0);
        else
        {
            double part = (length - least) / length * (most / (most - least)), factor = part * part * ((763.6753236814714 - 40.0) / 763.6753236814714);
            (warpX, warpZ) = (warpX * factor, warpZ * factor);
        }
        var corners = new[] { Octaves(r, x, z), Octaves(r, x + more, z), Octaves(r, x, z + more), Octaves(r, x + more, z + more) };
        double middle = (double)((float)half * (1f / 32f));
        double[] amplitudes = [.. Enumerable.Range(0, r.Octaves).Select(l => GameMath.BiLerp(corners[0].Amplitudes[l], corners[1].Amplitudes[l], corners[2].Amplitudes[l], corners[3].Amplitudes[l], middle, middle))];
        double[] thresholds = [.. Enumerable.Range(0, r.Octaves).Select(l => GameMath.BiLerp(corners[0].Thresholds[l], corners[1].Thresholds[l], corners[2].Thresholds[l], corners[3].Thresholds[l], middle, middle))];
        var weights = r.Near.WeightsAt(x + 0.5f, z + 0.5f, new float[r.Count]);
        var column = r.Noise.ForColumn(0.5 / TerraGenConfig.terrainNoiseVerticalScale, amplitudes, thresholds, (double)blockX + warpX, (double)blockZ + warpZ);
        int lower = (int)((float)r.Ocean[k * r.SizeX + j] * r.OceanFactor);
        double threshold = 0.0, lowered = 0.0;
        for (int m = 0; m < weights.Length; m++)
        {
            if (weights[m] == 0f) continue;
            threshold += (double)(weights[m] * r.Curves[m][r.Sea]);
            lowered += (double)(weights[m] * r.Curves[m][r.Sea + lower]);
        }
        bool air = false, wet = false;
        if (threshold > column.BoundMin)
        {
            double sign = column.NoiseSign((double)r.Sea, 0.0 - NormalizedSimplexNoise.NoiseValueCurveInverse(threshold));
            air = sign <= 0.0 || !(threshold < column.BoundMax);
        }
        if (lowered > column.BoundMin)
        {
            double sign = column.NoiseSign((double)r.Sea, 0.0 - NormalizedSimplexNoise.NoiseValueCurveInverse(lowered));
            wet = sign <= 0.0 || !(lowered < column.BoundMax);
        }
        return (air, wet);
    }

    [Theory]
    [InlineData(1, 1, 33, 33)]
    [InlineData(2, 0, 33, 33)]
    [InlineData(3, 1, 33, 33)]
    [InlineData(4, 0, 32, 17)]
    public void Water_at_sea_level_is_the_same(int seed, int least, int sizeX, int sizeZ)
    {
        var region = Coast(seed, least, sizeX, sizeZ);
        Threads.For((sizeX + 1) / 2, region.WorkOut);
        int airy = 0, watery = 0, looked = 0;
        for (int j = 0; j < sizeX; j++)
        {
            for (int k = 0; k < sizeZ; k++)
            {
                int at = k * sizeX + j;
                if (region.Settled[at])
                {
                    Assert.True(!region.Wet[at] && region.Kinds[at] == CoastRegion.Kind.None);
                    continue;
                }
                var (air, wet) = Plainly(region, j, k);
                var kind = air && region.Ocean[at] >= region.Enough ? CoastRegion.Kind.Start
                    : wet && (least > 0 || j == 0 || k == 0 || j == sizeX - 1 || k == sizeZ - 1) ? CoastRegion.Kind.Unsure : CoastRegion.Kind.None;
                Assert.True((wet, kind) == (region.Wet[at], region.Kinds[at]), $"{j}, {k}: {(wet, kind)} in the mod, {(region.Wet[at], region.Kinds[at])} here");
                looked++;
                if (air) airy++;
                if (wet) watery++;
            }
        }
        Assert.True(airy > 0 && airy < looked && watery > 0 && watery < looked, $"{airy} and {watery} of {looked}: too much alike to say anything");
    }

    [Fact]
    public void Landforms_at_a_place_are_the_same()
    {
        var region = Coast(9, 1, 2, 2);
        var random = new Random(9);
        var mixture = new LandformMixture(region.Near, region.Count);
        for (int i = 0; i < 2000; i++)
        {
            float x = random.NextSingle() * 32, z = i % 5 == 0 ? random.Next(33) : random.NextSingle() * 32;
            var game = region.Near.WeightsAt(x, z, new float[region.Count]);
            mixture.At(x, z);
            int[] there = [.. Enumerable.Range(0, game.Length).Where(l => game[l] != 0f)];
            Assert.Equal(there, mixture.Landform[..mixture.Found]);
            Assert.Equal(there.Select(l => BitConverter.SingleToInt32Bits(game[l])), mixture.Weight[..mixture.Found].Select(BitConverter.SingleToInt32Bits));
        }
    }

    /// <summary>The mod's way to fill the map, with its lists, and calling itself for each step.</summary>
    sealed class PlainFlood(int[] result, bool[] settled, bool[] wet, int sizeX, CoastFlood.SeaBeyond? isSea)
    {
        struct Point
        {
            public int X;
            public int Z;
        }

        readonly BitArray visitedPoints = new(settled);
        readonly List<Point> pointsToStartFlood = [];
        readonly List<Point> pointsToExamine = [];

        public void Run(List<int> start, List<int> unsure)
        {
            foreach (int at in start) pointsToStartFlood.Add(new Point { X = at % sizeX, Z = at / sizeX });
            foreach (int at in unsure) pointsToExamine.Add(new Point { X = at % sizeX, Z = at / sizeX });
            if ((pointsToStartFlood.Count <= 0 && pointsToExamine.Count <= 0) || visitedPoints.HasAllSet()) return;
            bool finished = false;
            bool examined = false;
            while (!finished)
            {
                if (pointsToStartFlood.Count > 0)
                {
                    Point first = pointsToStartFlood.First();
                    pointsToStartFlood.Remove(first);
                    visitedPoints[first.Z * sizeX + first.X] = true;
                    RecursiveFloodFill(first);
                }
                else if (pointsToExamine.Count > 0 && !examined)
                {
                    for (int n = 0; n < pointsToExamine.Count; n++)
                    {
                        Point item = pointsToExamine[n];
                        if (isSea == null)
                        {
                            Count(item);
                            continue;
                        }
                        if (item.X == 0 && isSea(item.X, item.Z, -1, 0))
                        {
                            Count(item);
                            continue;
                        }
                        if (item.X == sizeX - 1 && isSea(item.X, item.Z, 1, 0))
                        {
                            Count(item);
                            continue;
                        }
                        if (item.Z == 0 && isSea(item.X, item.Z, 0, -1))
                        {
                            Count(item);
                            continue;
                        }
                        if (item.Z == sizeX - 1 && isSea(item.X, item.Z, 0, 1)) Count(item);
                    }
                    examined = true;
                }
                else finished = true;
            }
        }

        void Count(Point item)
        {
            result[item.Z * sizeX + item.X] = 1;
            pointsToStartFlood.Add(item);
            visitedPoints[item.Z * sizeX + item.X] = true;
        }

        void RecursiveFloodFill(Point workingPoint)
        {
            TestUpFill(workingPoint);
            TestRightFill(workingPoint);
            TestDownFill(workingPoint);
            TestLeftFill(workingPoint);
        }

        void TestUpFill(Point workingPoint)
        {
            if (workingPoint.Z - 1 < 0) return;
            workingPoint.Z--;
            if (visitedPoints[workingPoint.Z * sizeX + workingPoint.X]) return;
            TestPointDuringFill(workingPoint);
            if (result[workingPoint.Z * sizeX + workingPoint.X] != 0)
            {
                result[(workingPoint.Z + 1) * sizeX + workingPoint.X] = 1;
                RecursiveFloodFill(workingPoint);
            }
            else result[workingPoint.Z * sizeX + workingPoint.X] = 2;
        }

        void TestRightFill(Point workingPoint)
        {
            if (workingPoint.X + 1 >= sizeX) return;
            workingPoint.X++;
            if (visitedPoints[workingPoint.Z * sizeX + workingPoint.X]) return;
            TestPointDuringFill(workingPoint);
            if (result[workingPoint.Z * sizeX + workingPoint.X] != 0)
            {
                result[workingPoint.Z * sizeX + (workingPoint.X - 1)] = 1;
                RecursiveFloodFill(workingPoint);
            }
            else result[workingPoint.Z * sizeX + workingPoint.X] = 2;
        }

        void TestDownFill(Point workingPoint)
        {
            if (workingPoint.Z + 1 >= sizeX) return;
            workingPoint.Z++;
            if (visitedPoints[workingPoint.Z * sizeX + workingPoint.X]) return;
            TestPointDuringFill(workingPoint);
            if (result[workingPoint.Z * sizeX + workingPoint.X] != 0)
            {
                result[(workingPoint.Z - 1) * sizeX + workingPoint.X] = 1;
                RecursiveFloodFill(workingPoint);
            }
            else result[workingPoint.Z * sizeX + workingPoint.X] = 2;
        }

        void TestLeftFill(Point workingPoint)
        {
            if (workingPoint.X - 1 < 0) return;
            workingPoint.X--;
            if (visitedPoints[workingPoint.Z * sizeX + workingPoint.X]) return;
            TestPointDuringFill(workingPoint);
            if (result[workingPoint.Z * sizeX + workingPoint.X] != 0)
            {
                result[workingPoint.Z * sizeX + (workingPoint.X + 1)] = 1;
                RecursiveFloodFill(workingPoint);
            }
            else result[workingPoint.Z * sizeX + workingPoint.X] = 2;
        }

        void TestPointDuringFill(Point workingPoint)
        {
            pointsToStartFlood.Remove(workingPoint);
            pointsToExamine.Remove(workingPoint);
            visitedPoints[workingPoint.Z * sizeX + workingPoint.X] = true;
            if (wet[workingPoint.Z * sizeX + workingPoint.X]) result[workingPoint.Z * sizeX + workingPoint.X] = 2;
        }
    }

    const int Wide = 33;

    /// <summary>Fills a map both ways, and returns it.</summary>
    /// <param name="settled">0 where the place is known to be land, 1 for sea, -1 if it has to be found out.</param>
    static int[] Compare(System.Func<int, int, int> settled, System.Func<int, int, bool> isWet, System.Func<int, int, bool> isStart, CoastFlood.SeaBeyond? isSea, string where)
    {
        var result = new int[Wide * Wide];
        bool[] done = new bool[result.Length], wet = new bool[result.Length];
        List<int> start = [], unsure = [];
        for (int x = 0; x < Wide; x++)
        {
            for (int z = 0; z < Wide; z++)
            {
                int at = z * Wide + x, known = settled(x, z);
                if (known >= 0)
                {
                    done[at] = true;
                    result[at] = known;
                    continue;
                }
                wet[at] = isWet(x, z);
                if (isStart(x, z))
                {
                    start.Add(at);
                    result[at] = 1;
                }
                else if (wet[at] && (isSea == null || x == 0 || z == 0 || x == Wide - 1 || z == Wide - 1)) unsure.Add(at);
            }
        }
        var expected = (int[])result.Clone();
        new PlainFlood(expected, done, wet, Wide, isSea).Run(start, unsure);
        CoastFlood.Fill(result, (bool[])done.Clone(), wet, Wide, start, unsure, isSea);
        for (int at = 0; at < result.Length; at++) Assert.True(expected[at] == result[at], $"{where}: {at % Wide}, {at / Wide} is {expected[at]} in the mod, {result[at]} here");
        return result;
    }

    [Fact]
    public void Coasts_are_filled_the_same_way()
    {
        int[] seen = new int[3];
        int beyond = 0;
        for (int seed = 0; seed < 50; seed++)
        {
            var random = new Random(seed);
            // Patches of water, from small basins to nearly everything, with single places changed.
            var shape = Noise(2, 3 + seed % 7 * 2, seed);
            double share = 0.3 + seed % 5 * 0.1;
            bool[] odd = [.. Enumerable.Range(0, Wide * Wide).Select(_ => random.Next(12) == 0)], starts = [.. odd.Select(_ => random.Next(60) == 0)];
            int[] settled = [.. odd.Select(_ => random.Next(15) == 0 ? random.Next(2) : -1)];
            bool IsWet(int x, int z) => shape.Noise(x, z) < share != odd[z * Wide + x];
            // The mod may also start at a place that doesn't count as wet.
            bool IsStart(int x, int z) => seed % 10 >= 3 && starts[z * Wide + x] && (IsWet(x, z) || seed % 3 == 0);
            bool IsSea(int x, int z, int stepX, int stepZ)
            {
                beyond++;
                return ((x * 7 + z * 13 + stepX * 5 + stepZ * 3 + seed) & 3) == 0;
            }
            CoastFlood.SeaBeyond? isSea = null;
            if (seed % 2 != 0) isSea = IsSea;
            foreach (int value in Compare((x, z) => settled[z * Wide + x], IsWet, IsStart, isSea, $"map {seed}")) seen[value]++;
        }
        Assert.True(seen.Min() > 1000 && beyond > 100, $"{string.Join(" ", seen)}, {beyond}: too much alike to say anything");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Simple_coasts_are_filled_the_same_way(bool edgesMatter)
    {
        CoastFlood.SeaBeyond? always = null, never = null;
        if (edgesMatter)
        {
            always = (_, _, _, _) => true;
            never = (_, _, _, _) => false;
        }
        static bool None(int x, int z) => false;
        static bool All(int x, int z) => true;
        // Nothing but water, nothing but land
        Assert.Contains(1, Compare((_, _) => -1, All, All, always, "sea everywhere"));
        Assert.Contains(1, Compare((_, _) => -1, All, None, always, "water everywhere"));
        Assert.Equal(!edgesMatter, Compare((_, _) => -1, All, None, never, "a lake up to the edge").Contains(1));
        Assert.All(Compare((_, _) => -1, None, None, always, "land"), v => Assert.Equal(0, v));
        Assert.All(Compare((_, _) => 0, All, None, always, "settled land"), v => Assert.Equal(0, v));
        Assert.All(Compare((_, _) => 1, All, None, always, "settled sea"), v => Assert.Equal(1, v));
        // Only one place at an edge or in a corner has water
        foreach (var (atX, atZ) in new[] { (0, 0), (Wide - 1, 0), (0, Wide - 1), (Wide - 1, Wide - 1), (16, 0), (0, 16), (Wide - 1, 16), (16, Wide - 1) })
        {
            Assert.Contains(2, Compare((_, _) => -1, (x, z) => (x, z) == (atX, atZ), None, always, $"{atX}, {atZ}"));
        }
        // Basins that don't touch each other, one of them with sea
        Compare((_, _) => -1, (x, z) => x % 8 != 0 && z % 8 != 0, (x, z) => (x, z) == (12, 12), never, "basins");
        Compare((x, _) => x == 16 ? 0 : -1, All, (x, z) => (x, z) == (3, 3), always, "two halves");
    }

    // The cache

    [Fact]
    public void Only_the_newest_coast_maps_are_kept()
    {
        var cache = new Dictionary<XZ, int[]>();
        var order = new Queue<XZ>();
        void Add(int number, bool limited = true)
        {
            cache.TryAdd(new XZ(number, -number), [number]);
            if (limited) CoastCache.Limit(cache, order, new XZ(number, -number), 256);
        }
        int[] Kept() => [.. cache.Keys.Select(k => k.X).Order()];

        for (int i = 0; i < 256; i++) Add(i);
        Assert.Equal(256, cache.Count);
        Add(0); // was there already, and isn't added again
        Assert.Equal((256, 256), (cache.Count, order.Count));
        for (int i = 256; i < 300; i++) Add(i);
        Assert.Equal(Enumerable.Range(44, 256), Kept());
        Assert.Equal(270, cache[new XZ(270, -270)][0]);
        // One that was dropped can come back, as the newest.
        Add(3);
        Assert.Equal(Enumerable.Range(45, 255).Prepend(3), Kept());
        Assert.Equal(256, order.Count);

        // The setting is off for a while, and then on again.
        for (int i = 1000; i < 1100; i++) Add(i, limited: false);
        Assert.Equal(356, cache.Count);
        Add(2000);
        Assert.Equal((256, 256), (cache.Count, order.Count));
        Assert.True(cache.ContainsKey(new XZ(2000, -2000)));
    }

    // Stepping aside

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Something() => SomethingElse() + 1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int SomethingElse() => Environment.ProcessId;

    static void Nothing() { }

    [Fact]
    public void Switched_off_the_mod_does_it()
    {
        var part = new TerraPretyPart(AccessTools.Method(typeof(TerraPretyMapsTests), nameof(Something)));
        Assert.True(part.MayRun);
        MF.Config = new MikeFixConfig { SpeedUpTerraPretyMaps = false };
        Assert.False(part.MayRun);
        TheModDoesIt();
        MF.Config = new MikeFixConfig { SpeedUpTerraPretyMaps = true };
        Assert.True(part.MayRun);
    }

    static void TheModDoesIt()
    {
        int[] before = [1, 2, 3], result = before;
        var map = new object();
        Assert.True(TerraPretyMapsPatch.BeforeUpheaval(map, 4, 4, ref result));
        Assert.True(TerraPretyMapsPatch.BeforeOceans(map, 0, 0, 4, 4, ref result));
        Assert.True(TerraPretyMapsPatch.BeforeLandforms(map, 0, 0, 4, 4, ref result));
        Assert.True(TerraPretyMapsPatch.BeforeCoasts(map, 0, 0, 4, 4, ref result));
        TerraPretyMapsPatch.AfterCoastKept(map, 0, 0);
        Assert.Same(before, result);
    }

    /// <summary>Also if the change is in something that the replaced method calls, since that isn't called any more.</summary>
    [Theory]
    [InlineData(nameof(Something))]
    [InlineData(nameof(SomethingElse))]
    public void Changes_by_another_mod_are_left_alone(string changed)
    {
        MethodInfo method = AccessTools.Method(typeof(TerraPretyMapsTests), nameof(Something)), other = AccessTools.Method(typeof(TerraPretyMapsTests), changed);
        var patch = new HarmonyMethod(typeof(TerraPretyMapsTests), nameof(Nothing));
        foreach (var (mod, mayRun) in new[] { ("mikefix-tests-terrapretymaps", true), ("someothermod", false) })
        {
            var harmony = new Harmony(mod);
            try
            {
                harmony.Patch(other, prefix: patch);
                Assert.Equal(mayRun, new TerraPretyPart(method).MayRun);
            }
            finally { harmony.UnpatchAll(harmony.Id); }
        }
    }

    [Fact]
    public void Without_the_mod_nothing_happens()
    {
        var log = DispatchProxy.Create<ILogger, TerrainGenTests.Log>();
        var harmony = new Harmony("mikefix-tests-terrapretymaps");
        try
        {
            TerraPretyMapsPatch.Apply(harmony, log);
            Assert.Empty(harmony.GetPatchedMethods());
            Assert.Empty(((TerrainGenTests.Log)(object)log).Lines);
            TheModDoesIt();
        }
        finally { harmony.UnpatchAll(harmony.Id); }
    }
}
