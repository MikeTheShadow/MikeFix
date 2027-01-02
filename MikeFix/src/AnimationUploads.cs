using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Config;
using Vintagestory.Client.NoObf;

namespace MikeFix;

/// <summary>
/// The game writes the pose of every creature into the same buffer on the graphics card, right after drawing the creature before it. The card then has to finish that
/// one first. Here each pose gets new memory, and the driver frees the old one when it's no longer needed.
/// </summary>
internal static class AnimationUploadsPatch
{
    /// <summary>What a buffer holds. A short pose leaves the end of a longer one before it in there, and new memory starts out without it.</summary>
    internal sealed class Contents(int floats)
    {
        public readonly float[] Values = new float[floats];

        /// <summary>False if the data doesn't fit, which is left to the game.</summary>
        public bool Write(float[] data, int offset, int count)
        {
            if (offset < 0 || count < 0 || count > data.Length || offset > Values.Length - count) return false;
            Array.Copy(data, 0, Values, offset, count);
            return true;
        }
    }

    static readonly ConditionalWeakTable<UBO, Contents> contents = new();

    public static void Apply(Harmony harmony) =>
        harmony.Patch(AccessTools.Method(typeof(UBO), nameof(UBO.Update), [typeof(object), typeof(int), typeof(int)]), prefix: new(typeof(AnimationUploadsPatch), nameof(NewMemory)));

    /// <summary>In place of the game's own writing, if this is a pose. Offset and size are in bytes.</summary>
    static bool NewMemory(UBO __instance, object data, int offset, int size)
    {
        int whole = __instance.Size;
        if (!MF.Config.FasterAnimationUploads || data is not float[] pose || whole != GlobalConstants.MaxAnimatedElements * 64 || offset % 4 != 0 || size % 4 != 0)
        {
            contents.Remove(__instance);
            return true;
        }
        if (!contents.TryGetValue(__instance, out var known))
        {
            // The card has to finish its work for this, but it happens only once per buffer.
            contents.Add(__instance, known = new(whole / 4));
            GL.BindBuffer(BufferTarget.UniformBuffer, __instance.Handle);
            GL.GetBufferSubData(BufferTarget.UniformBuffer, 0, whole, known.Values);
        }
        if (!known.Write(pose, offset / 4, size / 4))
        {
            contents.Remove(__instance);
            return true;
        }
        __instance.Bind();
        // All in one call. Writing the pose and the rest one after the other costs more than it saves.
        GL.BufferData(BufferTarget.UniformBuffer, whole, known.Values, BufferUsageHint.DynamicDraw);
        __instance.Unbind();
        return false;
    }
}
