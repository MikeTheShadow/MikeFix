using System;
using System.Runtime.CompilerServices;
using Vintagestory.API.Common;
using Xunit;

namespace MikeFix.Tests;

public class CompactionTests
{
    sealed class World { public readonly byte[] Data = new byte[1000]; }

    sealed class Texture(World world)
    {
        public World World = world;
        ~Texture() => GC.KeepAlive(World);
    }

    sealed class Quiet : LoggerBase
    {
        protected override void LogImpl(EnumLogType logType, string format, params object[] args) { }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static WeakReference Closed() => new(new Texture(new World()).World, trackResurrection: true);

    [Fact]
    public void One_collection_keeps_what_a_finalizer_leads_to_and_a_full_one_does_not()
    {
        // Another test may collect at the same moment, and then it was more than one.
        bool kept = false;
        for (int i = 0; i < 20 && !kept; i++)
        {
            var once = Closed();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
            kept = once.IsAlive;
        }
        Assert.True(kept);

        var fully = Closed();
        HeapCompactor.CompactFully("test", new Quiet());
        Assert.False(fully.IsAlive);
    }
}
