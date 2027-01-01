using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;

namespace MikeFix;

/// <summary>
/// In singleplayer the server and the client live in one process and each build their own blocks, items and
/// creatures from the same files. Once both have finished their own passes, equal data is shared between them.
/// On a dedicated server or a client that joined one, the passes run on the one side there is.
/// </summary>
internal static class BothSides
{
    static readonly object gate = new();
    static readonly List<ICoreAPI> ready = [];

    /// <summary>Call when a side has finished its own passes. The last side to call does the work.</summary>
    public static void Ready(ICoreAPI api, bool expectOther, ILogger log, Action<string, Action> step)
    {
        ICoreAPI[] sides;
        lock (gate)
        {
            // Something left from a world that was closed while loading must not be mixed with this one.
            ready.RemoveAll(other => other.Side == api.Side);
            ready.Add(api);
            if (expectOther && ready.Count < 2) return;
            sides = ready.ToArray();
            ready.Clear();
        }
        Run(sides, log, step);
    }

    /// <summary>A static reference to a side would keep its closed world in memory.</summary>
    public static void Forget(ICoreAPI api)
    {
        lock (gate) ready.Remove(api);
    }

    static void Run(ICoreAPI[] sides, ILogger log, Action<string, Action> step)
    {
        if (sides.Length > 1 && MF.Config.ShareBetweenServerAndClient) step("JSON of both sides", () => ShareJson(sides, log));
        if (MF.Config.ShareIdenticalBlockSounds) step("block sounds", () => BlockSoundSharing.Run(sides, log));
        if (MF.Config.ShareIdenticalKeyframes) step("animation keyframes", () => KeyframeSharing.Run(sides, log));
    }

    /// <summary>One pool per kind of JSON, as within a side, so a mod that edits a block can't reach a creature.</summary>
    static void ShareJson(ICoreAPI[] sides, ILogger log)
    {
        var sw = Stopwatch.StartNew();
        JsonPool attributes = new(), stacks = new(), behaviors = new();
        foreach (var api in sides)
        {
            if (MF.Config.ShareIdenticalCollectibleAttributes) ShareAttributes(api.World.Collectibles, attributes);
            if (MF.Config.ShareIdenticalStackAttributes) StackAttributeSharing.ShareCreativeStacks(api.World.Collectibles, stacks);
            if (MF.Config.ShareIdenticalEntityBehaviors) EntityBehaviorSharing.Share(api.World.EntityTypes, behaviors);
        }
        log.Notification("Shared JSON between server and client: {0:N0} block/item attributes, {1:N0} creative stacks and {2:N0} creature behaviors now reuse the other side's in {3} ms",
            attributes.Replaced, stacks.Replaced, behaviors.Replaced, sw.ElapsedMilliseconds);
    }

    public static void ShareAttributes(IEnumerable<CollectibleObject?> collectibles, JsonPool pool)
    {
        foreach (var collectible in collectibles)
        {
            if (collectible?.Attributes != null) pool.ShareIn(ref collectible.Attributes);
        }
    }
}

/// <summary>Tens of thousands of blocks each have their own copy of one of a few hundred sets of sounds.</summary>
internal static class BlockSoundSharing
{
    public static void Run(IEnumerable<ICoreAPI> sides, ILogger log)
    {
        var sw = Stopwatch.StartNew();
        var sets = new Dictionary<string, BlockSounds>();
        int replaced = sides.Sum(api => Share(api.World.Blocks, sets));
        log.Notification("Shared block sounds: {0:N0} blocks now reuse one of {1:N0} distinct sets in {2} ms", replaced, sets.Count, sw.ElapsedMilliseconds);
    }

    public static int Share(IEnumerable<Block?> blocks, Dictionary<string, BlockSounds> sets)
    {
        int replaced = 0;
        var key = new StringBuilder();
        foreach (var block in blocks)
        {
            var sounds = block?.Sounds;
            if (sounds == null) continue;
            key.Clear();
            if (!Describe(sounds, key)) continue;
            if (sets.TryAdd(key.ToString(), sounds)) continue;
            var first = sets[key.ToString()];
            if (ReferenceEquals(first, sounds)) continue;
            block!.Sounds = first;
            replaced++;
        }
        return replaced;
    }

    /// <summary>Writes down everything two sets can differ in. False for a mod's own class, which may have more.</summary>
    static bool Describe(BlockSounds s, StringBuilder key)
    {
        if (s.GetType() != typeof(BlockSounds)) return false;
        key.Append(s.Ambient).Append('|').Append((int)s.AmbientSoundType).Append('|').Append(s.AmbientMaxDistanceMerge.ToString("R")).Append('|').Append(s.AmbientBlockCount.ToString("R"));
        if (!(Describe(s.Walk, key) && Describe(s.Inside, key) && Describe(s.Break, key) && Describe(s.Place, key) && Describe(s.Hit, key))) return false;
        if (s.ByTool == null) return true;
        key.Append("|tools");
        foreach (var (tool, sounds) in s.ByTool.OrderBy(t => t.Key))
        {
            key.Append('{').Append((int)tool).Append(':');
            if (sounds != null && !Describe(sounds, key)) return false;
            key.Append('}');
        }
        return true;
    }

    static bool Describe(SoundAttributes a, StringBuilder key)
    {
        key.Append('[').Append(a.Location).Append(';').Append((int)a.Type).Append(';').Append(a.Range.ToString("R"));
        if (!Describe(a.Pitch, key) || !Describe(a.Volume, key)) return false;
        key.Append(']');
        return true;
    }

    static bool Describe(INatFloat? number, StringBuilder key)
    {
        if (number == null) key.Append(";-");
        // The same for every sound, with nothing to set.
        else if (number.GetType() == typeof(NatFloatOne) || number.GetType() == typeof(NatFloatVar25Random)) key.Append(';').Append(number.Type);
        else if (number.GetType() != typeof(NatFloat)) return false;
        else Describe((NatFloat)number, key);
        return true;
    }

    static void Describe(NatFloat f, StringBuilder key)
    {
        key.Append(';').Append(f.avg.ToString("R")).Append(',').Append(f.var.ToString("R")).Append(',').Append(f.offset.ToString("R")).Append(',').Append((int)f.dist);
    }
}

/// <summary>
/// Creature variants repeat the same animations, and every keyframe holds one large object per moved part. Only
/// those objects are shared. The game shares them itself when it copies a shape, and never changes one. The
/// keyframes and their dictionaries stay separate, because attaching gear to a creature adds to them.
/// </summary>
internal static class KeyframeSharing
{
    static readonly AccessTools.FieldRef<AnimationKeyFrame, IDictionary<ShapeElement, AnimationKeyFrameElement>?> byShapeElement =
        AccessTools.FieldRefAccess<AnimationKeyFrame, IDictionary<ShapeElement, AnimationKeyFrameElement>?>("ElementsByShapeElement");
    static readonly AccessTools.FieldRef<AnimationKeyFrameElement, int> frameOf = AccessTools.FieldRefAccess<AnimationKeyFrameElement, int>("Frame");

    readonly record struct Pose(int Frame, Vec Offset, Vec Stretch, Vec Rotation, Vec Origin, bool ShortestX, bool ShortestY, bool ShortestZ, Curves Curves);
    /// <summary>How a part moves from here to the next keyframe.</summary>
    readonly record struct Curves(EnumKeyFrameInterpolation Position, EnumKeyFrameInterpolation Rotation, EnumKeyFrameInterpolation Scale,
        Vec OffsetIn, Vec OffsetOut, Vec RotationIn, Vec RotationOut, Vec StretchIn, Vec StretchOut);
    /// <summary>The exact bits, because 0 equals -0.</summary>
    readonly record struct Vec(int? X, int? Y, int? Z)
    {
        public Vec(float? x, float? y, float? z) : this(Bits(x), Bits(y), Bits(z)) { }
        static int? Bits(float? value) => value is { } v ? BitConverter.SingleToInt32Bits(v) : null;
    }

    public sealed class Pool
    {
        readonly Dictionary<Pose, AnimationKeyFrameElement> poses = [];
        readonly HashSet<AnimationKeyFrame> done = new(ReferenceEqualityComparer.Instance);
        public int Total, Replaced;
        public int Distinct => poses.Count;

        public void Share(Shape? shape)
        {
            foreach (var animation in shape?.Animations ?? [])
            {
                foreach (var keyframe in animation?.KeyFrames ?? [])
                {
                    if (keyframe?.Elements != null && done.Add(keyframe)) Share(keyframe);
                }
            }
        }

        void Share(AnimationKeyFrame keyframe)
        {
            foreach (var (name, element) in keyframe.Elements.ToArray())
            {
                Total++;
                if (First(keyframe.Frame, element) is not { } first) continue;
                if (Replace(keyframe.Elements, name, first)) Replaced++;
            }
            // The same objects again, listed by the part they move. This is what the game animates with.
            if (byShapeElement(keyframe) is not { } resolved) return;
            // The game may be filling it right now, for a creature that has just come into view.
            if (resolved is Dictionary<ShapeElement, AnimationKeyFrameElement> many)
            {
                ShareWhileFilled(keyframe.Frame, many);
                return;
            }
            // The one for a few parts has room for all from the start and entries are only added at the end, so going through them one by one is safe.
            // Asking for all keys at once is not: that fails if one is added meanwhile.
            foreach (var (part, element) in resolved)
            {
                if (part != null && First(keyframe.Frame, element) is { } first) resolved[part] = first;
            }
        }

        /// <summary>If one is added meanwhile, this starts again. What is missed in the end only stays a copy of its own.</summary>
        void ShareWhileFilled(int frame, Dictionary<ShapeElement, AnimationKeyFrameElement> all)
        {
            for (int attempt = 0; attempt < 100; attempt++)
            {
                try
                {
                    foreach (var (part, element) in all)
                    {
                        if (part != null && First(frame, element) is { } first) Replace(all, part, first);
                    }
                    return;
                }
                catch (InvalidOperationException) { Thread.Yield(); }
            }
        }

        /// <summary>Only changes what an entry points to. The game may add gear to a creature meanwhile, so this must never add or move one.</summary>
        static bool Replace<TKey>(Dictionary<TKey, AnimationKeyFrameElement> all, TKey key, AnimationKeyFrameElement with) where TKey : notnull
        {
            ref var entry = ref CollectionsMarshal.GetValueRefOrNullRef(all, key);
            if (Unsafe.IsNullRef(ref entry)) return false;
            entry = with;
            return true;
        }

        /// <summary>The first equal object, or null if this is the first or it must stay as it is.</summary>
        AnimationKeyFrameElement? First(int frame, AnimationKeyFrameElement? e)
        {
            if (e == null || e.GetType() != typeof(AnimationKeyFrameElement)) return null;
            var pose = new Pose(frame, new(e.OffsetX, e.OffsetY, e.OffsetZ), new(e.StretchX, e.StretchY, e.StretchZ),
                new(e.RotationX, e.RotationY, e.RotationZ), new(e.OriginX, e.OriginY, e.OriginZ),
                e.RotShortestDistanceX, e.RotShortestDistanceY, e.RotShortestDistanceZ, new(e.PositionInterp, e.RotationInterp, e.ScaleInterp,
                new(e.OffsetTangentInX, e.OffsetTangentInY, e.OffsetTangentInZ), new(e.OffsetTangentOutX, e.OffsetTangentOutY, e.OffsetTangentOutZ),
                new(e.RotationTangentInX, e.RotationTangentInY, e.RotationTangentInZ), new(e.RotationTangentOutX, e.RotationTangentOutY, e.RotationTangentOutZ),
                new(e.StretchTangentInX, e.StretchTangentInY, e.StretchTangentInZ), new(e.StretchTangentOutX, e.StretchTangentOutY, e.StretchTangentOutZ)));
            if (poses.TryAdd(pose, e))
            {
                // The game only fills this in once a shape is first animated; another shape may already be.
                frameOf(e) = frame;
                return null;
            }
            var first = poses[pose];
            return ReferenceEquals(first, e) ? null : first;
        }
    }

    public static void Run(IEnumerable<ICoreAPI> sides, ILogger log)
    {
        var sw = Stopwatch.StartNew();
        var pool = new Pool();
        foreach (var api in sides)
        {
            foreach (var type in api.World.EntityTypes)
            {
                if (type?.Client is not { } client) continue;
                pool.Share(client.LoadedShape);
                foreach (var shape in client.LoadedAlternateShapes ?? []) pool.Share(shape);
            }
        }
        log.Notification("Shared animation keyframes: {0:N0} of {1:N0} entries now reuse one of {2:N0} distinct ones in {3} ms",
            pool.Replaced, pool.Total, pool.Distinct, sw.ElapsedMilliseconds);
    }
}
