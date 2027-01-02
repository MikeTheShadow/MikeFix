using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using MikeFix;
using Xunit;

namespace MikeFix.Tests;

/// <summary>The replacements in the two shaders that draw land.</summary>
public class ChunkShadersTests
{
    static string Shader(string name) => Include(File.ReadAllText(Path.Combine(GameFolder.Path, "assets/game/shaders", name)), []);

    /// <summary>As the game does it: each file once.</summary>
    static string Include(string code, HashSet<string> done) => Regex.Replace(code, "^#include\\s+(.*)", m =>
        done.Add(m.Groups[1].Value.Trim()) ? Include(File.ReadAllText(Path.Combine(GameFolder.Path, "assets/game/shaderincludes", m.Groups[1].Value.Trim())), done) : "", RegexOptions.Multiline);

    static int Count(string text, string part) => text.Split(part).Length - 1;

    [Theory]
    [InlineData("chunkopaque")]
    [InlineData("chunktopsoil")]
    public void Fits_the_shaders_of_the_installed_game(string pass)
    {
        string vertex = Shader(pass + ".vsh"), fragment = Shader(pass + ".fsh");
        var shadows = ChunkShadersPatch.Edit(pass, vertex, fragment, true, false)!.Value;
        Assert.Equal(vertex.Replace("\r\n", "\n"), shadows.Vertex);
        Assert.Contains("#version 400 core", shadows.Fragment);
        Assert.DoesNotContain("for (int x = -1", shadows.Fragment);
        var leaner = ChunkShadersPatch.Edit(pass, vertex, fragment, false, true)!.Value;
        Assert.Contains("#version 330 core", leaner.Fragment);
        Assert.Contains("flat out vec4 climateTint;", leaner.Vertex);
        Assert.DoesNotContain("climateColorMapUv", leaner.Fragment);
        var both = ChunkShadersPatch.Edit(pass, vertex, fragment, true, true)!.Value;
        Assert.Equal(leaner.Vertex, both.Vertex);
        Assert.Contains("climateTint", both.Fragment);
        Assert.Contains("textureGather", both.Fragment);
        Assert.Null(ChunkShadersPatch.Edit(pass, vertex, fragment, false, false));
        var exact = ChunkShadersPatch.Edit(pass, vertex, fragment, false, false, true)!.Value;
        Assert.Equal(fragment.Replace("\r\n", "\n"), exact.Fragment);
        Assert.Equal(vertex.Replace("\r\n", "\n"), exact.Vertex.Replace(LeafDepthPatch.ExactPosition + "\n", ""));
        Assert.Contains(LeafDepthPatch.ExactPosition, exact.Vertex);
        Assert.Null(ChunkShadersPatch.Edit(pass, exact.Vertex, exact.Fragment, false, false, true));
    }

    /// <summary>The game gives each texture a number by the order in which its own search finds them, so that search has to find the same ones in the same order.</summary>
    [Theory]
    [InlineData("chunkopaque")]
    [InlineData("chunktopsoil")]
    public void The_game_finds_the_same_textures(string pass)
    {
        static string[] Textures(string code) => [.. Regex.Matches(code, "(\\s|\\r\\n)uniform\\s*(?<type>sampler2DShadow|sampler2DArray|sampler2D|samplerCube)\\s*(\\[[\\d\\w]+\\])?\\s*(?<var>[\\d\\w]+)", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture).Select(m => m.Groups["var"].Value)];
        string vertex = Shader(pass + ".vsh"), fragment = Shader(pass + ".fsh");
        var edited = ChunkShadersPatch.Edit(pass, vertex, fragment, true, true)!.Value;
        Assert.Equal(Textures(vertex), Textures(edited.Vertex));
        Assert.Equal(Textures(fragment), Textures(edited.Fragment));
        Assert.Equal(1, Count(edited.Fragment, "uniform sampler2D terrainTexLinear;"));
    }

    [Fact]
    public void A_shader_that_looks_different_stays_as_it_is()
    {
        string vertex = Shader("chunkopaque.vsh"), fragment = Shader("chunkopaque.fsh");
        // Only the part that no longer fits is left out.
        var other = ChunkShadersPatch.Edit("chunkopaque", vertex, fragment.Replace("totalNear -= texture", "totalNear -= 2.0 * texture"), true, true)!.Value;
        Assert.DoesNotContain("textureGather", other.Fragment);
        Assert.Contains("climateTint", other.Fragment);
        Assert.Null(ChunkShadersPatch.Edit("chunkopaque", "void main() {}", "void main() {}", true, true));
        // Both stages have to agree, so one alone is not changed.
        Assert.Null(ChunkShadersPatch.Edit("chunkopaque", vertex.Replace("out float heretemp;", "out  float heretemp;"), fragment, false, true));
    }

    [Fact]
    public void The_depth_of_leaves_leaves_out_every_pixel_that_the_game_leaves_out()
    {
        string vertex = Shader("chunkopaque.vsh"), fragment = Shader("chunkopaque.fsh");
        foreach (string code in new[] { fragment, ChunkShadersPatch.Edit("chunkopaque", vertex, fragment, true, true)!.Value.Fragment })
        {
            string depth = LeafDepthPatch.DepthOnly(code)!;
            string main = depth[depth.IndexOf("void main()")..];
            Assert.Contains("float aTest = texColor.a + max(0.0, 1 - rgba.a) * min(1, texColor.a * 10) - lod0Fade;", main);
            Assert.Contains("WindModeWeakLowAlphaTest) aTest *= 4;", main);
            Assert.Contains("if (aTest < alphaTest + 0.01 || rgba.a < 0.01) discard;", main);
            Assert.DoesNotContain("#", main);
            Assert.Equal(Count(main, "{"), Count(main, "}"));
            string before = Regex.Replace(code.Replace("\r\n", "\n"), "//[^\n]*", "");
            Assert.StartsWith(before[..before.IndexOf("void main()")], depth);
        }
        // Another mod may leave out more pixels, or move them.
        Assert.Null(LeafDepthPatch.DepthOnly(fragment.Replace("float b = getBrightnessFromShadowMap();", "if (uv.x < 0) discard; float b = getBrightnessFromShadowMap();")));
        Assert.Null(LeafDepthPatch.DepthOnly(fragment.Replace("float glow = 0;", "float glow = 0; gl_FragDepth = 0;")));
        Assert.Null(LeafDepthPatch.DepthOnly(fragment.Replace("rgba.a < 0.005", "rgba.a < 0.1")));
        Assert.Null(LeafDepthPatch.DepthOnly("void main() {}"));
        Assert.Null(LeafDepthPatch.DepthOnly(fragment.Replace("void main() \r\n{", "void main() \r\n{ vec2 uv = uv2;").Replace("void main()\n{", "void main()\n{ vec2 uv = uv2;").Replace("void main() \n{", "void main() \n{ vec2 uv = uv2;")));
    }

    /// <summary>The sum over 4x4 pixels is the same as nine smoothed reads, worked out as the shader does.</summary>
    [Fact]
    public void Four_gathers_give_the_same_as_nine_reads()
    {
        var random = new Random(3);
        const int size = 16;
        var lit = new double[size, size];
        for (int i = 0; i < size * size; i++) lit[i / size, i % size] = random.Next(2);
        double Smooth(double x, double y) // a linear read of a shadow picture
        {
            double tx = x - 0.5, ty = y - 0.5;
            int ix = (int)Math.Floor(tx), iy = (int)Math.Floor(ty);
            double wx = tx - ix, wy = ty - iy;
            return (1 - wx) * (1 - wy) * lit[ix, iy] + wx * (1 - wy) * lit[ix + 1, iy] + (1 - wx) * wy * lit[ix, iy + 1] + wx * wy * lit[ix + 1, iy + 1];
        }
        double[] Gather(double x, double y) // in the order of textureGather
        {
            int ix = (int)Math.Floor(x - 0.5), iy = (int)Math.Floor(y - 0.5);
            return [lit[ix, iy + 1], lit[ix + 1, iy + 1], lit[ix + 1, iy], lit[ix, iy]];
        }
        static double Dot(double[] a, params double[] b) => a.Zip(b, (x, y) => x * y).Sum();
        for (int n = 0; n < 1000; n++)
        {
            double x = 3 + random.NextDouble() * 10, y = 3 + random.NextDouble() * 10, nine = 0;
            for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) nine += Smooth(x + dx, y + dy);
            double px = Math.Floor(x - 0.5), py = Math.Floor(y - 0.5), wx = x - 0.5 - px, wy = y - 0.5 - py, ox = 1 - wx, oy = 1 - wy;
            double four = Dot(Gather(px, py), ox, 1, oy, ox * oy) + Dot(Gather(px + 2, py), 1, wx, wx * oy, oy) + Dot(Gather(px, py + 2), ox * wy, wy, 1, ox) + Dot(Gather(px + 2, py + 2), wy, wx * wy, wx, 1);
            Assert.Equal(nine, four, 9);
        }
    }
}
