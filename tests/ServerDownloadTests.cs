using System.Linq;
using Xunit;

namespace MikeFix.Tests;

/// <summary>The download for servers has no window and none of the libraries for one. tools/server-download.sh starts the real thing.</summary>
public class ServerDownloadTests
{
    [Fact]
    public void A_dedicated_server_leaves_out_what_needs_a_window()
    {
        var everywhere = Patches.For(dedicatedServer: false).Select(f => f.Name).ToList();
        var server = Patches.For(dedicatedServer: true).Select(f => f.Name).ToList();

        Assert.Equal(["handbook item pages"], everywhere.Except(server));
    }
}
