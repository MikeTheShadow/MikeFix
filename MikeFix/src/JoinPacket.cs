using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.Common;

namespace MikeFix;

/// <summary>
/// The server builds one packet with every block, item, entity type and recipe, sends it to each joining
/// player and keeps it until shutdown (250 MB in the measured pack). This keeps it compressed instead and
/// unpacks it only while a player is being sent it.
/// A dedicated server holds the serialized bytes. In singleplayer the local client gets the packet object
/// itself and the server keeps that object in case someone joins over LAN; it is serialized here first.
/// The engine only asks whether Length is non-zero, so Length is always left in place.
/// </summary>
internal sealed class JoinPacket(BoxedPacket box)
{
    const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    readonly object gate = new();
    byte[]? packed;
    int length;
    int sending;

    public int Length => length;
    public int PackedLength => packed?.Length ?? 0;

    /// <summary>Compress the packet and free the original. False if there is none yet, or it is in use.</summary>
    public bool Store()
    {
        lock (gate)
        {
            if (packed != null || sending > 0) return false;
            var objectField = box.GetType().GetField("packet", AnyInstance);
            if (box.Length == 0)
            {
                if (objectField?.GetValue(box) is not { } content) return false;
                var serialize = typeof(BoxedPacket).GetMethod("Serialize", AnyInstance)
                    ?? throw new MissingMethodException("BoxedPacket.Serialize");
                serialize.Invoke(box, [content]);
            }
            if (box.buffer == null || box.Length == 0) return false;

            var bytes = box.buffer.AsSpan(0, box.Length);
            var compressed = Compress(bytes);
            if (!UnpacksTo(compressed, bytes)) throw new InvalidDataException("the compressed join packet did not unpack to the original");

            length = box.Length;
            packed = compressed;
            box.buffer = null;
            // Once Length is set the engine sends the bytes and never looks at the object again.
            objectField?.SetValue(box, null);
            return true;
        }
    }

    public void BeginSend()
    {
        lock (gate)
        {
            sending++;
            // Length no longer matches once the engine has disposed the packet at shutdown.
            if (packed == null || box.buffer != null || box.Length != length) return;
            var bytes = new byte[length];
            using var unpack = Unpack(packed);
            unpack.ReadExactly(bytes);
            box.buffer = bytes;
        }
    }

    /// <summary>The engine copies the bytes before it returns, so the buffer can go as soon as nobody else is sending.</summary>
    public void EndSend()
    {
        lock (gate)
        {
            if (--sending == 0 && packed != null) box.buffer = null;
        }
    }

    static byte[] Compress(ReadOnlySpan<byte> bytes)
    {
        using var result = new MemoryStream();
        using (var brotli = new BrotliStream(result, CompressionLevel.Fastest, leaveOpen: true)) brotli.Write(bytes);
        return result.ToArray();
    }

    static BrotliStream Unpack(byte[] packed) => new(new MemoryStream(packed), CompressionMode.Decompress);

    static bool UnpacksTo(byte[] packed, ReadOnlySpan<byte> expected)
    {
        using var unpack = Unpack(packed);
        var chunk = new byte[81920];
        int n;
        while ((n = unpack.Read(chunk)) > 0)
        {
            if (n > expected.Length || !expected[..n].SequenceEqual(chunk.AsSpan(0, n))) return false;
            expected = expected[n..];
        }
        return expected.IsEmpty;
    }
}

/// <summary>Connects <see cref="JoinPacket"/> to the running server.</summary>
internal static class JoinPacketPatch
{
    public const string Name = "compressed join packet";

    // Keyed on the engine's packet, so an entry goes away with the server that owns it.
    static readonly ConditionalWeakTable<BoxedPacket, JoinPacket> packets = new();
    static FieldInfo? packetField;

    public static void Apply(Harmony harmony)
    {
        var server = AccessTools.TypeByName("Vintagestory.Server.ServerMain") ?? throw new TypeLoadException("ServerMain");
        var field = AccessTools.Field(server, "serverAssetsPacket") ?? throw new MissingFieldException("ServerMain.serverAssetsPacket");
        var send = AccessTools.Method(server, "SendServerAssets") ?? throw new MissingMethodException("ServerMain.SendServerAssets");
        harmony.Patch(send,
            prefix: new HarmonyMethod(typeof(JoinPacketPatch), nameof(SendPrefix)),
            finalizer: new HarmonyMethod(typeof(JoinPacketPatch), nameof(SendFinalizer)));
        packetField = field;
    }

    static JoinPacket? For(object server) =>
        packetField?.GetValue(server) is BoxedPacket box ? packets.GetValue(box, b => new JoinPacket(b)) : null;

    static void SendPrefix(object __instance, out JoinPacket? __state)
    {
        __state = null;
        // Switched off, only one that was stored before still has to be unpacked.
        var packet = MF.Config.CompressJoinPacket ? For(__instance)
            : packetField?.GetValue(__instance) is BoxedPacket box && packets.TryGetValue(box, out var stored) ? stored : null;
        __state = packet; // first, so that the finalizer counts down even if this fails
        packet?.BeginSend();
    }

    static Exception? SendFinalizer(Exception? __exception, JoinPacket? __state)
    {
        __state?.EndSend();
        return __exception;
    }

    /// <summary>The engine builds the packet on another thread, usually finishing just before the server is ready.</summary>
    public static void StoreWhenBuilt(ICoreServerAPI sapi, ILogger log, TimeSpan timeout)
    {
        try
        {
            // Without the patches nothing would unpack it, and nobody could join.
            if (!Patches.WillStay(Name))
            {
                if (Patches.IsOn(Name)) log.Notification("Not compressing the join packet: that is only safe with ScopeGlobalUnpatchAll");
                return;
            }
            if (For(sapi.World) is not { } packet) return;
            var sw = Stopwatch.StartNew();
            while (!packet.Store())
            {
                if (sw.Elapsed > timeout)
                {
                    log.Notification("The join packet was not ready or in use, leaving it uncompressed");
                    return;
                }
                Thread.Sleep(50);
            }
            log.Notification("Compressed the packet sent to joining players: {0} -> {1:0.0} MB in {2} ms",
                HeapCompactor.Mb(packet.Length), packet.PackedLength / (1024.0 * 1024.0), sw.ElapsedMilliseconds);
        }
        catch (Exception e)
        {
            log.Warning("Could not compress the join packet, leaving it as it is: {0}", e);
        }
    }
}
