using System;
using System.Linq;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.Client.NoObf;
using Xunit;

namespace MikeFix.Tests;

public class MeshPoolsTests
{
    [Theory]
    [InlineData(500000)]
    [InlineData(750000)]
    [InlineData(1000)]
    [InlineData(7)]
    public void There_is_always_room_for_what_is_needed(int full)
    {
        for (int needed = 0; needed <= full; needed += Math.Max(1, full / 997))
        {
            int size = MeshPoolsPatch.Size(needed, full);
            Assert.InRange(needed, 0, size);
            Assert.InRange(size, 1, full);
            Assert.True(size == full || size % 12 == 0); // 4 corners and 6 indices per face
            // What has just been fitted isn't changed again, neither now nor after a little more or less.
            Assert.False(MeshPoolsPatch.TooLarge(size, needed, full));
        }
        Assert.Equal(full, MeshPoolsPatch.Size(full, full));
    }

    [Fact]
    public void A_pool_shrinks_when_it_is_empty_or_four_times_too_large()
    {
        const int full = 500000;
        Assert.True(MeshPoolsPatch.TooLarge(full, 0, full));
        Assert.True(MeshPoolsPatch.TooLarge(full, full / 20, full));
        Assert.False(MeshPoolsPatch.TooLarge(full, full / 3, full));
        Assert.False(MeshPoolsPatch.TooLarge(MeshPoolsPatch.Size(0, full), 0, full));
    }

    static ModelDataPoolLocation Mesh(int from, int faces) => new() { VerticesStart = from, VerticesEnd = from + faces * 4, IndicesStart = from / 4 * 6, IndicesEnd = (from / 4 + faces) * 6 };

    [Fact]
    public void Meshes_side_by_side_are_moved_in_one_go()
    {
        Assert.Equal([(8, 20), (400, 4)], MeshPoolsPatch.Runs([Mesh(8, 2), Mesh(16, 3), Mesh(400, 1)])!);
        Assert.Empty(MeshPoolsPatch.Runs([])!);
    }

    [Fact]
    public void A_pool_that_is_not_as_we_know_it_is_left_alone()
    {
        Assert.Null(MeshPoolsPatch.Runs([Mesh(16, 3), Mesh(8, 2)])); // order
        Assert.Null(MeshPoolsPatch.Runs([Mesh(8, 3), Mesh(16, 2)])); // overlap
        var triangles = Mesh(8, 2);
        triangles.IndicesEnd -= 3;
        Assert.Null(MeshPoolsPatch.Runs([triangles]));
        Assert.Null(MeshPoolsPatch.Runs([Mesh(6, 1)]));
    }

    [Fact]
    public void Packing_is_only_worth_it_for_half_the_size_and_not_again_right_after()
    {
        const int full = 500000;
        for (int used = 0; used <= full; used += 1009)
            foreach (int room in new[] { full, MeshPoolsPatch.Size(full / 3, full), MeshPoolsPatch.Size(full / 5, full) })
            {
                if (!MeshPoolsPatch.WorthPacking(room, used, full)) continue;
                int packed = MeshPoolsPatch.Size(used * 9 / 8, full);
                Assert.InRange(packed, used, room / 2 + 12);
                Assert.False(MeshPoolsPatch.WorthPacking(packed, used, full));
                Assert.False(MeshPoolsPatch.TooLarge(packed, used, full));
            }
        Assert.False(MeshPoolsPatch.WorthPacking(full, full * 6 / 10, full));
        Assert.True(MeshPoolsPatch.WorthPacking(full, full * 4 / 10, full));
    }

    /// <summary>The game's sizes of these pictures are written in the middle of a long method, so at least their order has to be the one we know.</summary>
    [Fact]
    public void The_pictures_of_effects_are_those_of_the_game()
    {
        Assert.Equal([4, 2, 3, 9, 8], EffectBuffersPatch.Bloom.Select(x => (int)x.Buffer));
        Assert.Equal([7], EffectBuffersPatch.GodRays.Select(x => (int)x.Buffer));
        foreach (string field in new[] { "RenderBloom", "RenderGodRays", "frameBuffers" }) Assert.NotNull(AccessTools.Field(typeof(ClientPlatformWindows), field));
        Assert.NotNull(AccessTools.Field(typeof(MeshDataPoolMasterManager), "modelPools"));
    }
}
