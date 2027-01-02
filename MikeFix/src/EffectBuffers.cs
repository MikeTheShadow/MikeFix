using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.Client.NoObf;

namespace MikeFix;

/// <summary>
/// The game keeps the pictures for bloom and god rays on the graphics card even while these effects are off, when nothing is drawn into them or read from them.
/// They are reduced to a single pixel until the effect is switched on.
/// </summary>
internal static class EffectBuffersPatch
{
    /// <summary>Which picture, and which part of the width and height of the window it has.</summary>
    internal static readonly (EnumFrameBuffer Buffer, int Part, PixelInternalFormat Format)[] Bloom =
    [
        (EnumFrameBuffer.FindBright, 1, PixelInternalFormat.Rgba16f),
        (EnumFrameBuffer.BlurHorizontalMedRes, 2, PixelInternalFormat.Rgba8), (EnumFrameBuffer.BlurVerticalMedRes, 2, PixelInternalFormat.Rgba8),
        (EnumFrameBuffer.BlurHorizontalLowRes, 4, PixelInternalFormat.Rgba8), (EnumFrameBuffer.BlurVerticalLowRes, 4, PixelInternalFormat.Rgba8),
    ], GodRays = [(EnumFrameBuffer.GodRays, 2, PixelInternalFormat.Rgba16f)];

    static readonly ConditionalWeakTable<FrameBufferRef, object> reduced = new();

    public static void Apply(Harmony harmony) =>
        harmony.Patch(AccessTools.Method(typeof(ClientPlatformWindows), nameof(ClientPlatformWindows.RenderPostprocessingEffects)), prefix: new(typeof(EffectBuffersPatch), nameof(Fit)));

    /// <summary>Right before the effects are drawn, so a picture has its full size again in the first frame that uses it.</summary>
    static void Fit(List<FrameBufferRef> ___frameBuffers, bool ___OffscreenBuffer, bool ___RenderBloom, bool ___RenderGodRays)
    {
        if (!___OffscreenBuffer) return; // no effects at all
        bool all = !MF.Config.SkipUnusedEffectBuffers;
        Resize(___frameBuffers, Bloom, all || ___RenderBloom || ClientSettings.Bloom);
        Resize(___frameBuffers, GodRays, all || ___RenderGodRays || ClientSettings.GodRayQuality > 0);
    }

    static void Resize(List<FrameBufferRef> buffers, (EnumFrameBuffer, int, PixelInternalFormat)[] effect, bool used)
    {
        if (buffers.Count == 0 || buffers[0] is not { } window) return;
        foreach (var (which, part, format) in effect)
        {
            if (buffers[(int)which] is not { ColorTextureIds.Length: 1 } buffer || reduced.TryGetValue(buffer, out object? wasKnown) != used || wasKnown is false) continue;
            int width = window.Width / part, height = window.Height / part;
            if (width < 1 || height < 1) continue;
            GL.BindTexture(TextureTarget.Texture2D, buffer.ColorTextureIds[0]);
            if (used)
            {
                GL.TexImage2D(TextureTarget.Texture2D, 0, format, width, height, 0, PixelFormat.Rgba, PixelType.UnsignedByte, nint.Zero);
                reduced.Remove(buffer);
            }
            else
            {
                GL.GetTexLevelParameter(TextureTarget.Texture2D, 0, GetTextureParameter.TextureInternalFormat, out int isFormat);
                GL.GetTexLevelParameter(TextureTarget.Texture2D, 0, GetTextureParameter.TextureWidth, out int isWidth);
                GL.GetTexLevelParameter(TextureTarget.Texture2D, 0, GetTextureParameter.TextureHeight, out int isHeight);
                // Another mod may have given it another size or format, which we couldn't bring back.
                bool known = isFormat == (int)format && isWidth == width && isHeight == height;
                if (known) GL.TexImage2D(TextureTarget.Texture2D, 0, format, 1, 1, 0, PixelFormat.Rgba, PixelType.UnsignedByte, new byte[4]);
                reduced.Add(buffer, known);
            }
            GL.BindTexture(TextureTarget.Texture2D, 0);
        }
    }
}
