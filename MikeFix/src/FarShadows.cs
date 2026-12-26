using System;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;

namespace MikeFix;

/// <summary>
/// The game draws the shadows of everything far away anew for every frame, which takes the graphics card up to a
/// quarter of its time. This keeps the picture for a few frames. Its position is relative to the camera, so while
/// it is kept, the matrix that finds a spot on it moves along. Shadows close by are drawn every frame as before. Only if asked for: at 60 fps, every third frame can be seen.
/// </summary>
internal static class FarShadowsPatch
{
    /// <summary>At low frame rates, moving shadows would otherwise visibly lag behind.</summary>
    const long MaxAgeMs = 100;
    const double MaxDistance = 4;

    static readonly AccessTools.FieldRef<ClientEventManager, ClientMain> gameOf = AccessTools.FieldRefAccess<ClientEventManager, ClientMain>("game");
    static readonly AccessTools.FieldRef<ClientMain, float[]> matrixOf = AccessTools.FieldRefAccess<ClientMain, float[]>("toShadowMapSpaceMatrixFar");

    static readonly KeptPicture picture = new();
    /// <summary>Whose picture it is. Weak, so that it doesn't keep a closed world in memory.</summary>
    static readonly WeakReference<ClientMain?> drawnFor = new(null);
    static bool skipping;

    public static void Apply(Harmony harmony) =>
        harmony.Patch(AccessTools.Method(typeof(ClientEventManager), nameof(ClientEventManager.TriggerRenderStage)), prefix: new HarmonyMethod(typeof(FarShadowsPatch), nameof(Prefix)));

    static bool Prefix(ClientEventManager __instance, EnumRenderStage stage)
    {
        if (stage is not (EnumRenderStage.ShadowFar or EnumRenderStage.ShadowFarDone)) return true;
        var game = gameOf(__instance);
        var camera = game.EntityPlayer?.CameraPos;
        if (camera == null) return true;
        if (stage == EnumRenderStage.ShadowFar)
        {
            bool sameWorld = drawnFor.TryGetTarget(out var before) && ReferenceEquals(before, game);
            skipping = sameWorld && picture.TryKeep(Every(MF.Config.RedrawFarShadowsEvery, game.AmbientManager.ShadowQuality), camera, Environment.TickCount64, matrixOf(game));
            return !skipping;
        }
        // The game undoes here what it set up for drawing the picture, so both stages run or neither does.
        if (skipping) return false;
        picture.Drawn(camera, Environment.TickCount64, matrixOf(game));
        drawnFor.SetTarget(game);
        return true;
    }

    /// <summary>
    /// On the lowest shadow quality the game draws no picture for what is close. The one we could keep then has all shadows, the player's own among them, and those must not lag.
    /// </summary>
    internal static int Every(int wanted, int shadowQuality) => shadowQuality > 1 ? wanted : 1;

    public sealed class KeptPicture
    {
        readonly float[] matrix = new float[16];
        double x, y, z;
        long drawnAt;
        int age;
        bool any;

        public void Drawn(Vec3d camera, long now, float[] live)
        {
            Array.Copy(live, matrix, 16);
            (x, y, z) = (camera.X, camera.Y, camera.Z);
            drawnAt = now;
            age = 0;
            any = true;
        }

        /// <summary>True if the picture is good for this frame too; <paramref name="live"/> then fits the camera's new position.</summary>
        public bool TryKeep(int every, Vec3d camera, long now, float[] live)
        {
            double dx = camera.X - x, dy = camera.Y - y, dz = camera.Z - z;
            if (!any || ++age >= every || now - drawnAt > MaxAgeMs || dx * dx + dy * dy + dz * dz > MaxDistance * MaxDistance) return false;
            Array.Copy(matrix, live, 16);
            for (int i = 0; i < 3; i++) live[12 + i] = (float)(matrix[12 + i] + matrix[i] * dx + matrix[4 + i] * dy + matrix[8 + i] * dz);
            return true;
        }
    }
}
