using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Vintagestory.GameContent;
using Xunit;

namespace MikeFix.Tests;

public class ChiselledTurningTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    [InlineData(-90)]
    [InlineData(-180)]
    public void Every_box_is_turned_as_in_the_game(int degrees)
    {
        var game = (BlockEntityMicroBlock)RuntimeHelpers.GetUninitializedObject(typeof(BlockEntityMicroBlock));
        var before = new List<uint>();
        // All edges along x and z, with changing heights and materials.
        for (uint i = 0; i < 65536; i++)
        {
            uint y1 = i * 7 % 16, y2 = y1 + i % (16 - y1);
            uint box = i & 15 | (i >> 4 & 15) << 8 | (i >> 8 & 15) << 12 | (i >> 12 & 15) << 20 | y1 << 4 | y2 << 16 | i * 31 % 256 << 24;
            if (ChiselledTurningPatch.IsUpright(box)) before.Add(box);
        }
        Assert.InRange(before.Count, 20_000, 60_000);
        var after = new List<uint>(before);
        game.TransformList(degrees, null, after);
        int turns = ((degrees / 90) % 4 + 4) % 4;
        for (int i = 0; i < before.Count; i++)
        {
            if (after[i] != ChiselledTurningPatch.Turn(before[i], turns)) Assert.Fail($"{before[i]:x}: the game has {after[i]:x}, we have {ChiselledTurningPatch.Turn(before[i], turns):x}");
        }
    }
}
