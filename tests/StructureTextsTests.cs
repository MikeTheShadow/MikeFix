using System;
using System.Linq;
using Vintagestory.API.MathTools;
using Xunit;

namespace MikeFix.Tests;

public class StructureTextsTests
{
    [Fact]
    public void Texts_and_bytes_are_the_same_as_the_games()
    {
        var random = new Random(1);
        for (int i = 0; i < 20_000; i++)
        {
            var bytes = new byte[i % 70];
            random.NextBytes(bytes);
            if (i % 3 == 0) for (int k = 0; k < bytes.Length; k++) if (random.Next(3) > 0) bytes[k] = 0;
            if (i % 5 == 0) Array.Fill(bytes, (byte)255, 0, bytes.Length / 2);
            var text = Ascii85.Encode(bytes);
            Assert.Equal(text, StructureTextsPatch.Encode(bytes));
            Assert.Equal(bytes, StructureTextsPatch.Decode(text));
        }
    }

    /// <summary>Whatever the game reads, we read the same way, and whatever it refuses is left to it.</summary>
    [Fact]
    public void Broken_texts_are_left_to_the_game()
    {
        var random = new Random(2);
        int refused = 0, read = 0;
        for (int i = 0; i < 50_000; i++)
        {
            var text = new string([.. Enumerable.Range(0, random.Next(14)).Select(_ => random.Next(12) == 0 ? 'z' : random.Next(60) == 0 ? (char)random.Next(20, 400) : (char)random.Next('!', i % 2 == 0 ? 'v' : 'r'))]);
            byte[]? game;
            try { game = Ascii85.Decode(text); }
            catch (FormatException) { game = null; }
            var ours = StructureTextsPatch.Decode(text);
            if (game == null) Assert.Null(ours);
            else if (ours != null) Assert.Equal(game, ours);
            if (game == null) refused++;
            else if (ours != null) read++;
        }
        Assert.True(refused > 1000 && read > 1000, $"{refused} {read}");
    }
}
