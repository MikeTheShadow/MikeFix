using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Util;
using Xunit;
using Xunit.Abstractions;

namespace MikeFix.Tests;

/// <summary>
/// The models of the installed game, animated by the game's own code, once as they are and once with ShareIdenticalKeyframes and
/// SmallerAnimators. MIKEFIX_TEST_MODS=folder also takes the models of all mods in there.
/// </summary>
[Collection("config")]
public class MobPoseTests(ITestOutputHelper output)
{
    sealed class Model(string name, string text)
    {
        public readonly string Name = name;
        public readonly Shape Alone = Read(name, text), Shared = Read(name, text);
        static Shape Read(string name, string text) => JsonUtil.ToObject<Shape>(text, "game");
    }

    /// <summary>One creature of its own: what it does, and where that puts each part of its body.</summary>
    sealed class Mob(Shape shape, string animation)
    {
        readonly ClientAnimator animator = new(() => 1.0, shape.Animations, shape.Elements, shape.JointsById);
        readonly Dictionary<string, AnimationMetaData> does = new()
        {
            [animation] = new AnimationMetaData { Code = animation, Animation = animation, AnimationSpeed = 1, Weight = 1, EaseInSpeed = 999, EaseOutSpeed = 999 }.Init(),
        };

        /// <summary>The numbers the graphics card gets, bit by bit.</summary>
        public int[] After(float seconds)
        {
            animator.OnFrame(does, seconds);
            return [.. animator.Matrices.Select(BitConverter.SingleToInt32Bits)];
        }
    }

    static IEnumerable<(string Name, string Text)> Files()
    {
        string game = Path.Combine(Environment.GetEnvironmentVariable("VINTAGE_STORY") ?? "/opt/vintagestory", "assets");
        foreach (var file in Directory.EnumerateFiles(game, "*.json", SearchOption.AllDirectories).Where(f => f.Contains("/shapes/entity/")).Order(StringComparer.Ordinal))
            yield return (Path.GetRelativePath(game, file), File.ReadAllText(file));
        if (Environment.GetEnvironmentVariable("MIKEFIX_TEST_MODS") is not { Length: > 0 } mods) yield break;
        foreach (var mod in Directory.EnumerateFiles(mods, "*.zip").Order(StringComparer.Ordinal))
        {
            using var zip = ZipFile.OpenRead(mod);
            foreach (var entry in zip.Entries.Where(e => e.FullName.Contains("/shapes/entity/") && e.FullName.EndsWith(".json")))
            {
                using var reader = new StreamReader(entry.Open());
                yield return (Path.GetFileName(mod) + ":" + entry.FullName, reader.ReadToEnd());
            }
        }
    }

    List<Model> Load()
    {
        var models = new List<Model>();
        int unreadable = 0;
        foreach (var (name, text) in Files())
        {
            if (!text.Contains("keyframes", StringComparison.OrdinalIgnoreCase)) continue;
            Model model;
            try { model = new(name, text); }
            catch (Exception) { unreadable++; continue; }
            if (model.Alone.Animations is not { Length: > 0 }) continue;
            models.Add(model);
        }
        // As in the game: merged once all are loaded, prepared when a creature is first seen.
        var pool = new KeyframeSharing.Pool();
        foreach (var model in models) pool.Share(model.Shared);
        var log = DispatchProxy.Create<ILogger, MemorySaversTests.Answers>();
        models.RemoveAll(m =>
        {
            try { m.Alone.InitForAnimations(log, m.Name); m.Shared.InitForAnimations(log, m.Name); return false; }
            catch (Exception) { unreadable++; return true; }
        });
        output.WriteLine($"{models.Count} models, {unreadable} left out, {pool.Replaced:N0} of {pool.Total:N0} positions shared, {pool.Distinct:N0} kept");
        Assert.True(models.Count > 100 && pool.Replaced > pool.Total / 2);
        Assert.True(unreadable < models.Count / 20, $"{unreadable} models could not be used");
        return models;
    }

    static (double?, double?, double?, double?, double?, double?, double?, double?, double?, double?, double?, double?, bool, bool, bool) Numbers(AnimationKeyFrameElement e) =>
        (e.OffsetX, e.OffsetY, e.OffsetZ, e.StretchX, e.StretchY, e.StretchZ, e.RotationX, e.RotationY, e.RotationZ, e.OriginX, e.OriginY, e.OriginZ, e.RotShortestDistanceX, e.RotShortestDistanceY, e.RotShortestDistanceZ);

    /// <summary>Both walk, but one began earlier. The times are odd so that they meet between two positions as well as on them.</summary>
    [Fact]
    public void Two_mobs_can_be_at_different_moments_of_the_same_animation()
    {
        int pairs = 0, different = 0;
        var wrong = new List<string>();
        foreach (var model in Load())
        {
            foreach (var code in model.Alone.Animations.Where(a => a?.Code != null && a.KeyFrames is { Length: > 0 } && a.KeyFrames.All(k => k.Frame < a.QuantityFrames)).Select(a => a.Code.ToLowerInvariant()).Distinct())
            {
                Mob early = new(model.Alone, code), late = new(model.Alone, code), sharedEarly = new(model.Shared, code), sharedLate = new(model.Shared, code);
                if (!early.After(0.37f).AsSpan().SequenceEqual(sharedEarly.After(0.37f))) wrong.Add($"{model.Name}: {code}, alone");
                bool differ = false;
                foreach (float seconds in new[] { 0.01f, 0.13f, 0.4f, 0.71f })
                {
                    int[] a = early.After(seconds), b = late.After(seconds), c = sharedEarly.After(seconds), d = sharedLate.After(seconds);
                    if (!a.AsSpan().SequenceEqual(c)) wrong.Add($"{model.Name}: {code}, the early one");
                    if (!b.AsSpan().SequenceEqual(d)) wrong.Add($"{model.Name}: {code}, the late one");
                    if (a.AsSpan().SequenceEqual(b)) continue;
                    differ = true;
                    if (c.AsSpan().SequenceEqual(d)) wrong.Add($"{model.Name}: {code}, both at the same moment");
                }
                pairs++;
                if (differ) different++;
            }
        }
        output.WriteLine($"same animation: {pairs:N0} pairs of mobs, {different:N0} of them look different");
        Assert.Empty(wrong.Distinct());
        Assert.True(different > 300, $"only {different} pairs look different at all");
    }

    [Fact]
    public void Two_mobs_that_share_their_animations_each_move_their_own_way()
    {
        var before = MF.Config.SmallerAnimators;
        var harmony = new Harmony("mikefix-tests-mobs");
        AnimatorDepthPatch.Apply(harmony);
        try
        {
            // Under a name of another mod the feature would keep out of the way, and this would compare the game with itself.
            Assert.Empty(GameCode.OtherOwners([AccessTools.Method(typeof(ClientAnimator), "getMaxDepth")]));
            int animations = 0, pairs = 0, different = 0;
            var wrong = new List<string>();
            var models = Load();
            var shared = models.SelectMany(m => m.Shared.Animations).SelectMany(a => a.KeyFrames ?? []).SelectMany(k => k.Elements?.Values ?? Enumerable.Empty<AnimationKeyFrameElement>()).Distinct().ToDictionary(e => e, Numbers);
            foreach (var model in models)
            {
                var codes = model.Alone.Animations.Where(a => a?.Code != null && a.KeyFrames is { Length: > 0 } && a.KeyFrames.All(k => k.Frame < a.QuantityFrames)) // the game refuses others
                    .Select(a => a.Code.ToLowerInvariant()).Distinct().ToArray();
                for (int i = 0; i < codes.Length; i++)
                {
                    string first = codes[i], second = codes[(i + 1) % codes.Length];
                    MF.Config.SmallerAnimators = false;
                    Mob one = new(model.Alone, first), two = new(model.Alone, second);
                    MF.Config.SmallerAnimators = true;
                    Mob sharedOne = new(model.Shared, first), sharedTwo = new(model.Shared, second);
                    animations++;
                    bool differ = false;
                    foreach (float seconds in new[] { 0.01f, 0.13f, 0.4f, 0.71f })
                    {
                        // Turn by turn, as when both stand next to each other.
                        int[] a = one.After(seconds), b = two.After(seconds), c = sharedOne.After(seconds), d = sharedTwo.After(seconds);
                        if (!a.AsSpan().SequenceEqual(c)) wrong.Add($"{model.Name}: {first}");
                        if (!b.AsSpan().SequenceEqual(d)) wrong.Add($"{model.Name}: {second}");
                        if (a.AsSpan().SequenceEqual(b)) continue;
                        differ = true;
                        if (c.AsSpan().SequenceEqual(d)) wrong.Add($"{model.Name}: {first} looks like {second}");
                    }
                    if (codes.Length < 2) continue;
                    pairs++;
                    if (differ) different++;
                }
            }
            output.WriteLine($"{animations:N0} animations, {pairs:N0} pairs of mobs, {different:N0} of them look different");
            Assert.Empty(wrong.Distinct());
            Assert.All(shared, e => Assert.Equal(e.Value, Numbers(e.Key))); // moving changes nothing that others use too
            Assert.True(different > 300, $"only {different} pairs look different at all");
        }
        finally
        {
            harmony.UnpatchAll(harmony.Id);
            MF.Config.SmallerAnimators = before;
        }
    }
}
