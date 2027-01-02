using System;
using System.IO;
using System.Linq;
using MikeFix;
using Vintagestory.API.MathTools;
using Xunit;

namespace MikeFix.Tests;

/// <summary>Only chunks whose shadow can't fall on anything in view are left out.</summary>
public class ShadowCastersTests
{
    /// <summary>Random views, lights and points in view: whatever is between such a point and the sun must be drawn.</summary>
    [Fact]
    public void Nothing_that_shades_a_point_in_view_is_left_out()
    {
        var random = new Random(5);
        double Between(double a, double b) => a + random.NextDouble() * (b - a);
        int left = 0, tried = 0;
        for (int v = 0; v < 300; v++)
        {
            double fov = Between(0.6, 2), aspect = Between(0.5, 3), yaw = Between(0, 6.3), pitch = Between(-1.5, 1.5), reach = Between(30, 300);
            var projection = Mat4d.Create();
            Mat4d.Perspective(projection, fov, aspect, 0.1, 2000);
            var camera = Mat4d.Create();
            Mat4d.RotateX(camera, camera, pitch);
            Mat4d.RotateY(camera, camera, yaw);
            double[] sun = [Between(-1, 1), Between(0.05, 1), Between(-1, 1)];
            double length = Math.Sqrt(sun.Sum(s => s * s));
            var view = new ShadowCastersPatch.ShadowView();
            view.Set(projection, camera, sun[0], sun[1], sun[2], reach);
            Assert.True(view.Ready);
            var both = Mat4d.Create();
            Mat4d.Multiply(both, projection, camera);
            for (int n = 0; n < 2000; n++)
            {
                double[] p = [Between(-reach, reach), Between(-reach, reach), Between(-reach, reach)];
                double Row(int r) => both[r] * p[0] + both[4 + r] * p[1] + both[8 + r] * p[2] + both[12 + r];
                if (p.Sum(c => c * c) > reach * reach || Row(3) <= 0 || Math.Abs(Row(0)) > Row(3) || Math.Abs(Row(1)) > Row(3)) continue;
                // A box somewhere on the way from the point to the sun, which it touches at a random place.
                double way = Between(0, 400);
                double[] r = [Between(0.5, 16), Between(0.5, 16), Between(0.5, 16)];
                double[] c = [.. Enumerable.Range(0, 3).Select(i => p[i] + sun[i] / length * way + Between(-r[i], r[i]))];
                Assert.True(view.MayBeSeen(c[0], c[1], c[2], r[0], r[1], r[2]));
                tried++;
            }
            for (int n = 0; n < 100; n++) if (!view.MayBeSeen(Between(-300, 300), Between(-100, 100), Between(-300, 300), 16, 16, 16)) left++;
        }
        Assert.True(tried > 20000, $"only {tried} points were in view");
        Assert.True(left > 10000, $"only {left} of 30000 boxes were left out"); // or it would be of no use
    }

    /// <summary>Random views and pictures: every point in view has to be on the part that is drawn.</summary>
    [Fact]
    public void Everything_in_view_is_on_the_part_that_is_drawn()
    {
        var random = new Random(7);
        double Between(double a, double b) => a + random.NextDouble() * (b - a);
        const int size = 4096;
        double drawn = 0;
        int tried = 0, near = 0;
        for (int v = 0; v < 300; v++)
        {
            double reach = Between(30, 300);
            var projection = Mat4d.Create();
            Mat4d.Perspective(projection, Between(0.6, 2), Between(0.5, 3), 0.1, 2000);
            var camera = Mat4d.Create();
            Mat4d.RotateX(camera, camera, Between(-1.5, 1.5));
            Mat4d.RotateY(camera, camera, Between(0, 6.3));
            Mat4d.Translate(camera, camera, [Between(-0.3, 0.3), Between(-0.3, 0.3), Between(-0.3, 0.3)]); // as when the view bobs
            double[] sun = [Between(-1, 1), Between(0.05, 1), Between(-1, 1)];
            var view = new ShadowCastersPatch.ShadowView();
            view.Set(projection, camera, sun[0], sun[1], sun[2], reach);
            Assert.NotNull(view.Edges);
            var light = Mat4d.Create();
            Mat4d.LookAt(light, sun, [0, 0, 0], [0, 1, 0]);
            var flat = Mat4d.Create();
            flat[0] = 1 / reach;
            flat[5] = 1 / reach;
            flat[10] = -1 / reach;
            var toPicture = Mat4d.Create();
            Mat4d.Multiply(toPicture, flat, light);
            var (left, right) = ShadowCastersPatch.Pixels(view, toPicture, 0, size);
            var (bottom, top) = ShadowCastersPatch.Pixels(view, toPicture, 1, size);
            drawn += (double)(right - left) * (top - bottom) / size / size;
            var both = Mat4d.Create();
            Mat4d.Multiply(both, projection, camera);
            double least = size;
            for (int n = 0; n < 3000; n++)
            {
                double[] p = [Between(-reach, reach), Between(-reach, reach), Between(-reach, reach)];
                double Row(double[] m, int r) => m[r] * p[0] + m[4 + r] * p[1] + m[8 + r] * p[2] + m[12 + r];
                if (p.Sum(c => c * c) > reach * reach || Row(both, 3) <= 0 || Math.Abs(Row(both, 0)) > Row(both, 3) || Math.Abs(Row(both, 1)) > Row(both, 3)) continue;
                double x = (Row(toPicture, 0) * 0.5 + 0.5) * size, y = (Row(toPicture, 1) * 0.5 + 0.5) * size;
                // Where the picture itself ends, there is nothing more to draw.
                Assert.InRange(x, left == 0 ? -1 : left + 3, right == size ? size + 1 : right - 3);
                Assert.InRange(y, bottom == 0 ? -1 : bottom + 3, top == size ? size + 1 : top - 3);
                least = Math.Min(least, Math.Min(Math.Min(x - left, right - x), Math.Min(y - bottom, top - y)));
                tried++;
            }
            if (least < size * 0.1) near++;
        }
        Assert.True(tried > 50000, $"only {tried} points were in view");
        Assert.True(drawn < 300 * 0.7, $"{drawn / 3:F0}% of the pictures are drawn");
        Assert.True(near > 200, $"the edge is close to what is in view in only {near} of 300 cases");
    }

    [Fact]
    public void Without_a_direction_of_the_light_nothing_is_decided()
    {
        var view = new ShadowCastersPatch.ShadowView();
        view.Set(Mat4d.Create(), Mat4d.Create(), 0, 0, 0, 100);
        Assert.False(view.Ready);
        view.Set(Mat4d.Create(), Mat4d.Create(), double.NaN, 1, 0, 100);
        Assert.False(view.Ready);
    }

    [Fact]
    public void Knows_how_far_the_shaders_of_the_installed_game_read_shadows()
    {
        string text = File.ReadAllText(Path.Combine(GameFolder.Path, "assets/game/shaderincludes/shadowcoords.vsh"));
        Assert.True(ShadowCastersPatch.KnowsRange(text));
        Assert.False(ShadowCastersPatch.KnowsRange(text.Replace("shadowRangeFar - 0.15", "shadowRangeFar - 0.5")));
    }
}
