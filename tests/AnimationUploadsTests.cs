using System.Linq;
using Xunit;

namespace MikeFix.Tests;

public class AnimationUploadsTests
{
    static float[] Pose(int floats, float value) => Enumerable.Repeat(value, floats).ToArray();

    [Fact]
    public void A_shorter_pose_leaves_the_end_of_the_longer_one_before_it()
    {
        var buffer = new AnimationUploadsPatch.Contents(64);
        Assert.True(buffer.Write(Pose(48, 1), 0, 48));
        Assert.True(buffer.Write(Pose(48, 2), 0, 16));
        Assert.Equal(Pose(16, 2).Concat(Pose(32, 1)).Concat(Pose(16, 0)), buffer.Values);
    }

    [Fact]
    public void A_write_in_the_middle_is_remembered()
    {
        var buffer = new AnimationUploadsPatch.Contents(64);
        Assert.True(buffer.Write(Pose(16, 1), 0, 16));
        Assert.True(buffer.Write(Pose(16, 2), 32, 16));
        Assert.Equal(2, buffer.Values[32]);
    }

    [Fact]
    public void What_does_not_fit_is_left_to_the_game()
    {
        var buffer = new AnimationUploadsPatch.Contents(64);
        Assert.False(buffer.Write(Pose(80, 1), 0, 80));
        Assert.False(buffer.Write(Pose(16, 1), 56, 16));
        Assert.False(buffer.Write(Pose(16, 1), 0, 32));
        Assert.All(buffer.Values, v => Assert.Equal(0, v));
    }
}
