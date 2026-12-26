using System;
using System.Linq;
using System.Reflection;
using Vintagestory.Common;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class JoinPacketTests
{
    static byte[] Payload(int n) => Enumerable.Range(0, n).Select(i => (byte)(i % 97)).ToArray();

    // The engine's buffer is larger than the used length, so the slack must not leak into the result.
    static BoxedPacket Serialized(byte[] payload)
    {
        var buffer = new byte[payload.Length * 2];
        payload.CopyTo(buffer, 0);
        return new BoxedPacket { buffer = buffer, Length = payload.Length };
    }

    static byte[] Used(BoxedPacket box) => box.buffer.AsSpan(0, box.Length).ToArray();

    [Fact]
    public void Storing_frees_the_buffer_but_keeps_the_length_the_engine_checks()
    {
        var box = Serialized(Payload(100_000));
        Assert.True(new JoinPacket(box).Store());
        Assert.Null(box.buffer);
        Assert.Equal(100_000, box.Length);
    }

    [Fact]
    public void A_join_sees_the_original_bytes_and_the_buffer_is_freed_afterwards()
    {
        var payload = Payload(100_000);
        var box = Serialized(payload);
        var packet = new JoinPacket(box);
        packet.Store();
        for (int join = 0; join < 2; join++)
        {
            packet.BeginSend();
            Assert.Equal(payload, Used(box));
            packet.EndSend();
            Assert.Null(box.buffer);
        }
    }

    [Fact]
    public void The_buffer_stays_until_the_last_of_two_overlapping_joins_is_done()
    {
        var box = Serialized(Payload(1000));
        var packet = new JoinPacket(box);
        packet.Store();
        packet.BeginSend();
        packet.BeginSend();
        packet.EndSend();
        Assert.NotNull(box.buffer);
        packet.EndSend();
        Assert.Null(box.buffer);
    }

    [Fact]
    public void Storing_during_a_join_leaves_the_buffer_alone()
    {
        var box = Serialized(Payload(1000));
        var packet = new JoinPacket(box);
        packet.BeginSend();
        Assert.False(packet.Store());
        Assert.NotNull(box.buffer);
        packet.EndSend();
        Assert.NotNull(box.buffer);
    }

    [Fact]
    public void A_packet_disposed_at_shutdown_is_not_brought_back()
    {
        var box = Serialized(Payload(1000));
        var packet = new JoinPacket(box);
        packet.Store();
        box.Dispose();
        packet.BeginSend();
        Assert.Null(box.buffer);
        packet.EndSend();
    }

    [Fact]
    public void A_packet_that_is_not_built_yet_is_not_stored()
    {
        Assert.False(new JoinPacket(new BoxedPacket()).Store());
    }

    // Singleplayer hands the client the packet object itself and never serializes it, but keeps it for LAN joins.
    [Fact]
    public void A_singleplayer_packet_object_is_replaced_by_the_bytes_a_LAN_join_would_have_sent()
    {
        var asm = typeof(BoxedPacket).Assembly;
        object Create(string name) => Activator.CreateInstance(asm.GetType(name, true)!, true)!;
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        var content = Create("Packet_Server");
        content.GetType().GetField("Id", any)!.SetValue(content, 19);
        var expected = new BoxedPacket();
        typeof(BoxedPacket).GetMethod("Serialize", any)!.Invoke(expected, [content]);
        Assert.True(expected.Length > 0);

        var box = (BoxedPacket)Create("Vintagestory.Server.BoxedPacket_ServerAssets");
        var graph = box.GetType().GetField("packet", any)!;
        graph.SetValue(box, content);
        var packet = new JoinPacket(box);

        Assert.True(packet.Store());
        Assert.Null(graph.GetValue(box));
        packet.BeginSend();
        Assert.Equal(Used(expected), Used(box));
    }

    sealed class FakeServer { public BoxedPacket? Packet; }

    [Fact]
    public void Nothing_is_kept_for_a_join_when_switched_off_but_a_stored_packet_is_still_sent()
    {
        var field = HarmonyLib.AccessTools.Field(typeof(JoinPacketPatch), "packetField");
        var (before, fieldBefore) = (MF.Config, field.GetValue(null));
        try
        {
            field.SetValue(null, typeof(FakeServer).GetField(nameof(FakeServer.Packet)));
            var server = new FakeServer { Packet = Serialized(Payload(100_000)) };
            JoinPacket? Send()
            {
                object?[] args = [server, null];
                HarmonyLib.AccessTools.Method(typeof(JoinPacketPatch), "SendPrefix").Invoke(null, args);
                return (JoinPacket?)args[1];
            }
            MF.Config = new MikeFixConfig { CompressJoinPacket = false };
            Assert.Null(Send());

            MF.Config = new MikeFixConfig { CompressJoinPacket = true };
            var packet = Send()!;
            packet.EndSend();
            Assert.True(packet.Store());
            MF.Config = new MikeFixConfig { CompressJoinPacket = false };
            Assert.Same(packet, Send());
            Assert.Equal(Payload(100_000), Used(server.Packet));
            packet.EndSend();
        }
        finally
        {
            MF.Config = before;
            field.SetValue(null, fieldBefore);
        }
    }
}
