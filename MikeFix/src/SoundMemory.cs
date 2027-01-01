using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;

namespace MikeFix;

/// <summary>
/// The game decodes every sound after the world is entered and keeps them all, although the sound system makes
/// its own copy of each one it plays. Sounds played once are decoded in the background when needed anyway. Looping
/// ones are decoded while the game waits, up to 0.1 s, so those stay: weather and surroundings, the sounds blocks
/// make by themselves, and any other that has been started that way before.
/// </summary>
internal static class SoundMemoryPatch
{
    public const string Name = "sound memory";
    const int Uploaded = 3;
    public static readonly TimeSpan UnusedFor = TimeSpan.FromMinutes(5);
    static readonly string[] keptFolders = ["sounds/weather/", "sounds/environment", "sounds/effect/tempstab", "sounds/effect/rift"];

    /// <summary>What is known about a sound. The table doesn't keep sounds of an earlier world alive.</summary>
    sealed class Use
    {
        public long LastUploaded;
        public bool Keep;
        /// <summary>For music, which may play for longer than it stays unused.</summary>
        public WeakReference<LoadedSoundNative>? Music;
    }

    static readonly ConditionalWeakTable<AudioData, Use> uses = new();
    /// <summary>Whether any was released so far, also if the settings have been turned off since.</summary>
    static volatile bool released;
    static readonly AccessTools.FieldRef<LoadedSoundNative, AudioMetaData> sampleOf = AccessTools.FieldRefAccess<LoadedSoundNative, AudioMetaData>("sample");

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(AudioMetaData), nameof(AudioMetaData.Load)), prefix: Mine(nameof(DecodeAgain)));
        harmony.Patch(AccessTools.Method(typeof(AudioMetaData), nameof(AudioMetaData.Load_Async)), prefix: Mine(nameof(DecodeAgain)));
        harmony.Patch(AccessTools.Method(typeof(LoadedSoundNative), "createSoundSource"), prefix: Mine(nameof(UploadPrefix)), postfix: Mine(nameof(UploadPostfix)));
        harmony.Patch(AccessTools.Method(typeof(ScreenManager), nameof(ScreenManager.LoadSoundsSlowAsync)), prefix: Mine(nameof(LoadSoundsSlowPrefix)));
        harmony.Patch(AccessTools.Method(typeof(ClientMain), nameof(ClientMain.LoadSound), [typeof(Vintagestory.API.Client.SoundParams)]), postfix: Mine(nameof(LoadSoundPostfix)));
    }

    static HarmonyMethod Mine(string name) => new(typeof(SoundMemoryPatch), name);

    /// <summary>With both settings off, sounds are the game's alone, unless some were released before that.</summary>
    static bool Active => released || MF.Config.ReleaseUnusedSounds || MF.Config.FreeMenuMusic;

    /// <summary>
    /// A released sound still says it was uploaded, because the ones playing from it ask for that. Only when it is
    /// wanted again does it count as not loaded, so that the game decodes it.
    /// </summary>
    internal static void DecodeAgain(AudioMetaData __instance)
    {
        if (!Active || Volatile.Read(ref __instance.Loaded) != Uploaded) return;
        if (__instance.Pcm == null) Interlocked.CompareExchange(ref __instance.Loaded, 0, Uploaded);
        // Still there and about to be played, so it must not be dropped before that.
        else if (uses.TryGetValue(__instance, out var use)) use.LastUploaded = Environment.TickCount64;
    }

    /// <summary>
    /// For the callers that take an uploaded sound without loading it, and when the sound device changes. It may also count as not
    /// loaded by now, if another thread is just about to decode it again. Without the sound, the game's code fails.
    /// </summary>
    static void UploadPrefix(LoadedSoundNative __instance)
    {
        var sample = sampleOf(__instance);
        if (!Active || sample.Pcm != null) return;
        sample.Load();
        // Another thread may be decoding it. The game waits this long too.
        for (int i = 0; i < 960 && Volatile.Read(ref sample.Loaded) == 1; i++) Thread.Sleep(1);
    }

    static void UploadPostfix(LoadedSoundNative __instance)
    {
        if (Active) uses.GetOrCreateValue(sampleOf(__instance)).LastUploaded = Environment.TickCount64;
    }

    static void LoadSoundPostfix(Vintagestory.API.Client.ILoadedSound __result)
    {
        if (!Active || __result is not LoadedSoundNative sound) return;
        var use = uses.GetOrCreateValue(sampleOf(sound));
        // Music is decoded on its own thread before it is played, so it needn't stay once it is over.
        if (sampleOf(sound).AutoUnload && sound.Params.SoundType is (EnumSoundType.Music or EnumSoundType.MusicGlitchunaffected)) use.Music = new(sound);
        else use.Keep = true;
    }

    /// <summary>For a sound that nobody plays any more. Should it be wanted again, it is decoded again.</summary>
    public static void Drop(LoadedSoundNative sound)
    {
        if (!Patches.WillStay(Name)) return; // nothing would decode it again
        var sample = sampleOf(sound);
        if (Volatile.Read(ref sample.Loaded) != Uploaded || !AssetUnloader.HasFile(sample.Asset)) return;
        released = true;
        uses.GetOrCreateValue(sample);
        sample.Pcm = null;
    }

    /// <summary>Takes the sounds that don't have to be ready off the list of those the game is about to decode.</summary>
    static void LoadSoundsSlowPrefix(ClientMain game)
    {
        if (!MF.Config.ReleaseUnusedSounds || !Patches.WillStay(Name)) return;
        var ambient = AmbientSounds(game.Blocks);
        foreach (var (location, sound) in ScreenManager.soundAudioDataAsyncLoadTemp.ToArray())
        {
            if (IsKept(location) || ambient.Contains(FileOf(location))) uses.GetOrCreateValue(sound).Keep = true;
            else if (!uses.GetOrCreateValue(sound).Keep) ScreenManager.soundAudioDataAsyncLoadTemp.Remove(location);
        }
    }

    public static bool IsKept(AssetLocation sound) => keptFolders.Any(folder => sound.BeginsWith("game", folder));

    /// <summary>Without the .ogg, which blocks leave out, and without the number of a randomly chosen variant.</summary>
    public static string FileOf(AssetLocation sound)
    {
        string path = sound.Path.EndsWith(".ogg") ? sound.Path[..^4] : sound.Path;
        return sound.Domain + ":" + path.TrimEnd('*').TrimEnd("0123456789".ToCharArray());
    }

    public static HashSet<string> AmbientSounds(IEnumerable<Block?> blocks)
    {
        var sounds = new HashSet<string>();
        foreach (var block in blocks)
        {
            if (block?.Sounds?.Ambient is { } ambient) sounds.Add(FileOf(ambient));
        }
        return sounds;
    }

    /// <summary>
    /// Only the main thread may do this: it is the one that copies sounds to the sound system.
    /// </summary>
    public static int Release(IEnumerable<AudioData> sounds, long now)
    {
        int count = 0;
        foreach (var data in sounds)
        {
            if (data is not AudioMetaData { Pcm: not null } sound || Volatile.Read(ref sound.Loaded) != Uploaded) continue;
            var use = uses.GetOrCreateValue(sound);
            if (use.Keep || now - use.LastUploaded < UnusedFor.TotalMilliseconds) continue;
            if (!AssetUnloader.HasFile(sound.Asset)) continue; // made by a mod, nothing could read it again
            // A new sound device needs it again while it plays.
            if (use.Music != null && use.Music.TryGetTarget(out var music) && !music.IsDisposed) continue;
            SoundMemoryPatch.released = true;
            sound.Pcm = null;
            count++;
        }
        return count;
    }

    /// <summary>
    /// Sounds stay in memory from one world to the next, but the settings may have changed. If a mod could now remove our patches, those released earlier have to count
    /// as not loaded, so that the game itself decodes them again. No world is running yet, so nothing plays from them.
    /// </summary>
    public static void WorldStarts()
    {
        if (!released || Patches.WillStay(Name)) return;
        foreach (var (data, _) in uses)
        {
            if (data is AudioMetaData { Pcm: null } sound) Interlocked.CompareExchange(ref sound.Loaded, 0, Uploaded);
        }
    }

    public static void ReleaseUnused(long? now = null)
    {
        if (!MF.Config.ReleaseUnusedSounds || !Patches.WillStay(Name)) return; // without the patches nothing would decode them again
        AudioData[] sounds;
        // Music is added to this list on another thread. If that happens right now, the next round is soon enough.
        try { sounds = ScreenManager.soundAudioData.Values.ToArray(); }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException) { return; }
        Release(sounds, now ?? Environment.TickCount64);
    }
}
