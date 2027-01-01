using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MikeFix.SmallWorlds;
using Xunit;

namespace MikeFix.Tests;

/// <summary>What the game has unloaded since the last save.</summary>
public sealed class SmallWorldStageTests : IDisposable
{
    readonly SmallWorldFiles files = new();
    readonly List<string> damaged = [];
    readonly List<Exception> noRoom = [];
    public void Dispose() => files.Dispose();

    string World => files.At("world");
    string Beside => World + Stage.Name;
    static byte[] Bytes(int seed, int length = 1000) => SmallWorldFiles.Bytes(seed, length);

    Stage Make(long inMemory) => new(World, damaged.Add, noRoom.Add, inMemory);

    static Dictionary<long, byte[]?> Moved(Stage stage, RecordKind kind)
    {
        var all = new Dictionary<long, byte[]?>();
        stage.MoveTo(kind, rows => { foreach (var (position, data) in rows) all.Add(position, data); });
        return all;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20_000)]
    [InlineData(1 << 30)]
    public void It_holds_the_newest_of_everything_in_memory_or_not(long inMemory)
    {
        using var stage = Make(inMemory);
        var expected = new Dictionary<(RecordKind, long), byte[]>();
        var random = new Random(3);
        for (int i = 0; i < 3000; i++)
        {
            var kind = (RecordKind)random.Next(3);
            switch (random.Next(40))
            {
                case 0:
                    var moved = Moved(stage, kind);
                    Assert.Equal(expected.Where(e => e.Key.Item1 == kind).OrderBy(e => e.Key.Item2).Select(e => (e.Key.Item2, e.Value)), moved.OrderBy(m => m.Key).Select(m => (m.Key, m.Value!)));
                    foreach (long position in moved.Keys) { expected.Remove((kind, position)); Assert.Null(stage.Get(kind, position)); }
                    break;
                case 1 when i % 5 == 0:
                    stage.Clear();
                    expected.Clear();
                    break;
                default:
                    (long, byte[])[] rows = [.. Enumerable.Range(0, random.Next(1, 6)).Select(n => ((long)random.Next(60), Bytes(i * 10 + n, random.Next(5) == 0 ? 0 : random.Next(3000))))];
                    stage.Set(kind, rows);
                    foreach (var (position, data) in rows) expected[(kind, position)] = data;
                    break;
            }
            long asked = random.Next(60);
            Assert.Equal(expected.GetValueOrDefault((kind, asked)), stage.Get(kind, asked));
        }
        Assert.Equal(inMemory < 1 << 30, File.Exists(Beside));
        Assert.Empty(damaged);
        Assert.Empty(noRoom);
    }

    /// <summary>A server that saves seldom unloads the same land again and again.</summary>
    [Fact]
    public void The_file_does_not_grow_without_end()
    {
        using var stage = Make(10_000);
        for (int i = 0; i < 2000; i++) stage.Set(RecordKind.Chunk, [(i % 30, Bytes(i))]);
        Assert.InRange(new FileInfo(Beside).Length, 1, 120_000);
        for (int i = 1970; i < 2000; i++) Assert.Equal(Bytes(i), stage.Get(RecordKind.Chunk, i % 30));
        Moved(stage, RecordKind.Chunk);
        Assert.Equal(0, new FileInfo(Beside).Length);
    }

    [Fact]
    public void What_was_changed_in_the_file_is_never_given_out()
    {
        using var stage = Make(0);
        stage.Set(RecordKind.Chunk, [(1, Bytes(1)), (2, Bytes(2))]);
        var file = (FileStream)HarmonyLib.AccessTools.Field(typeof(Stage), "file").GetValue(stage)!; // Windows lets nobody else write to it
        file.Position = 500; file.WriteByte(77); file.WriteByte(78);
        Assert.Null(stage.Get(RecordKind.Chunk, 1));
        Assert.Contains("Chunk 1", Assert.Single(damaged));
        Assert.Equal(Bytes(2), Assert.Single(Moved(stage, RecordKind.Chunk)).Value);
    }

    /// <summary>A full disk, for example. Here, a folder is where the file should be.</summary>
    [Fact]
    public void Without_room_it_stays_in_memory()
    {
        using var stage = Make(0);
        Directory.CreateDirectory(Beside);
        stage.Set(RecordKind.Chunk, [(1, Bytes(1)), (2, Bytes(2))]);
        Assert.Single(noRoom);
        Assert.Equal(Bytes(1), stage.Get(RecordKind.Chunk, 1));
        Assert.Equal(2, Moved(stage, RecordKind.Chunk).Count);
        Directory.Delete(Beside);
    }

    /// <summary>A file on a disk that gets full.</summary>
    sealed class Narrow(string path) : FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 0)
    {
        public long Room = long.MaxValue;
        public int Tried, Written;
        public override void Write(ReadOnlySpan<byte> data)
        {
            Tried++;
            int fits = (int)Math.Min(Room, data.Length);
            base.Write(data[..fits]);
            Room -= fits;
            Written += fits;
            if (fits < data.Length) throw new IOException("No space left on device");
        }
    }

    /// <summary>The same file, but from now on with a limit.</summary>
    Narrow Limit(Stage stage)
    {
        var field = HarmonyLib.AccessTools.Field(typeof(Stage), "file");
        ((FileStream)field.GetValue(stage)!).Dispose();
        var narrow = new Narrow(Beside);
        field.SetValue(stage, narrow);
        return narrow;
    }

    /// <summary>What still counts is moved to the front of the file. If the disk fails just then, a piece may be half written over itself.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(700)]
    [InlineData(2500)]
    public void Nothing_is_lost_if_the_disk_fails_while_the_file_is_made_smaller(int room)
    {
        using var stage = Make(1000);
        stage.Set(RecordKind.Chunk, [(100, Bytes(100, 900))]); // in memory
        for (int i = 0; i < 9; i++) stage.Set(RecordKind.Chunk, [(i, Bytes(i, i == 0 ? 300 : 1000))]);
        stage.Set(RecordKind.Chunk, [(0, Bytes(50, 200))]); // all others can move 300 bytes to the front, less than their own length
        var file = Limit(stage);
        file.Room = room;
        HarmonyLib.AccessTools.Field(typeof(Stage), "unused").SetValue(stage, 1_000_000L); // so that the next write makes it smaller first
        stage.Set(RecordKind.Chunk, [(20, Bytes(20))]);
        Assert.Single(noRoom);
        Assert.Equal(Bytes(50, 200), stage.Get(RecordKind.Chunk, 0));
        for (int i = 1; i < 9; i++) Assert.Equal(Bytes(i), stage.Get(RecordKind.Chunk, i));
        Assert.Equal(Bytes(20), stage.Get(RecordKind.Chunk, 20));
        Assert.Equal(11, Moved(stage, RecordKind.Chunk).Count);
        Assert.Empty(damaged);
    }

    /// <summary>On a full disk, that room is for the last saves.</summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 200)]
    public void If_making_the_file_smaller_fails_what_lies_behind_the_rest_is_given_back(bool oneInFront, int left)
    {
        using var stage = Make(0);
        if (oneInFront) stage.Set(RecordKind.MapRegion, [(1, Bytes(1, 200))]);
        stage.Set(RecordKind.Chunk, [(1, Bytes(1, 900))]); // not so much that it is made smaller before the disk fails
        stage.Set(RecordKind.Chunk, [(2, Bytes(2))]);
        stage.Set(RecordKind.Chunk, [(1, Bytes(3))]);
        var file = Limit(stage);
        file.Room = 0;
        HarmonyLib.AccessTools.Field(typeof(Stage), "unused").SetValue(stage, 1_000_000L);
        // The one that is replaced is forgotten first, so only the second chunk has to move. It stays in memory now.
        stage.Set(RecordKind.Chunk, [(1, Bytes(4))]);
        Assert.Equal(left, file.Length);
        Assert.Equal(Bytes(2), stage.Get(RecordKind.Chunk, 2));
        Assert.Equal(Bytes(4), stage.Get(RecordKind.Chunk, 1));
        Assert.Equal(oneInFront ? Bytes(1, 200) : null, stage.Get(RecordKind.MapRegion, 1));
        Assert.Empty(damaged);
    }

    [Fact]
    public void What_is_at_its_place_already_is_not_written_again()
    {
        using var stage = Make(0);
        for (int i = 0; i < 5; i++) stage.Set(RecordKind.Chunk, [(i, Bytes(i))]);
        var file = Limit(stage);
        HarmonyLib.AccessTools.Field(typeof(Stage), "unused").SetValue(stage, 1_000_000L);
        stage.Set(RecordKind.Chunk, [(5, Bytes(5))]);
        Assert.Equal(1000, file.Written);
        for (int i = 0; i < 6; i++) Assert.Equal(Bytes(i), stage.Get(RecordKind.Chunk, i));
    }

    /// <summary>When the disk is full, the room that was kept free is given up for the last saves. This must not take it.</summary>
    [Fact]
    public void After_a_failure_the_file_is_not_written_any_more()
    {
        using var stage = Make(0);
        stage.Set(RecordKind.Chunk, [(1, Bytes(1))]);
        var file = Limit(stage);
        file.Room = 100;
        stage.Set(RecordKind.Chunk, [(2, Bytes(2))]);
        Assert.Equal(1000, file.Length); // what was half written is gone
        file.Room = long.MaxValue;
        stage.Set(RecordKind.Chunk, [(3, Bytes(3))]);
        Assert.Equal(3, Moved(stage, RecordKind.Chunk).Count);
        stage.Set(RecordKind.Chunk, [(4, Bytes(4))]);
        Assert.Equal(1, file.Tried);
        Assert.Single(noRoom);
        Assert.Equal(Bytes(4), stage.Get(RecordKind.Chunk, 4));
    }

    /// <summary>On Windows, a virus scanner can hold it for a while.</summary>
    [Fact]
    public void A_file_that_was_left_and_cannot_be_deleted_does_not_keep_the_world_closed()
    {
        Directory.CreateDirectory(Beside);
        using var stage = Make(0);
        stage.Set(RecordKind.Chunk, [(1, Bytes(1))]);
        Assert.Equal(Bytes(1), stage.Get(RecordKind.Chunk, 1));
        Directory.Delete(Beside);
    }

    /// <summary>It would be forgotten anyway, and the file would stay.</summary>
    [Fact]
    public void Once_closed_it_makes_no_new_file()
    {
        var stage = Make(0);
        stage.Dispose();
        stage.Set(RecordKind.Chunk, [(1, Bytes(1))]);
        Assert.False(File.Exists(Beside));
        Assert.Empty(noRoom);
    }

    [Fact]
    public void The_file_is_emptied_as_soon_as_nothing_in_it_counts()
    {
        using var stage = Make(1000);
        stage.Set(RecordKind.Chunk, [(1, Bytes(1, 900)), (2, Bytes(2, 5000))]);
        Assert.Equal(5000, new FileInfo(Beside).Length);
        stage.Set(RecordKind.Chunk, [(2, Bytes(3, 50))]);
        Assert.Equal(0, new FileInfo(Beside).Length);
        Assert.Equal(Bytes(1, 900), stage.Get(RecordKind.Chunk, 1));
        Assert.Equal(Bytes(3, 50), stage.Get(RecordKind.Chunk, 2));
    }

    /// <summary>If the world doesn't take it, it is still here for the next save.</summary>
    [Fact]
    public void What_could_not_be_saved_is_kept()
    {
        using var stage = Make(0);
        stage.Set(RecordKind.Chunk, [(1, Bytes(1)), (2, Bytes(2))]);
        Assert.Throws<IOException>(() => stage.MoveTo(RecordKind.Chunk, _ => throw new IOException("not now")));
        Assert.Equal(2, Moved(stage, RecordKind.Chunk).Count);
    }

    [Fact]
    public void What_a_killed_game_left_is_gone_and_so_is_the_file_at_the_end()
    {
        File.WriteAllBytes(Beside, Bytes(1));
        using (var stage = Make(0))
        {
            Assert.False(File.Exists(Beside));
            Assert.Null(stage.Get(RecordKind.Chunk, 0));
            stage.Set(RecordKind.Chunk, [(1, Bytes(1))]);
            Assert.True(File.Exists(Beside));
        }
        Assert.False(File.Exists(Beside));
    }

    [Fact]
    public void Loading_while_something_is_unloaded_and_saved_always_finds_it()
    {
        using var stage = Make(5000);
        var world = new System.Collections.Concurrent.ConcurrentDictionary<long, byte[]>();
        for (int i = 0; i < 50; i++) world[i] = Bytes(i);
        bool done = false;
        var load = Task.Run(() =>
        {
            for (int i = 0; !done; i++) if (!Bytes(i % 50).SequenceEqual(stage.Get(RecordKind.Chunk, i % 50) ?? world[i % 50])) return false;
            return true;
        });
        for (int i = 0; i < 300; i++)
        {
            stage.Set(RecordKind.Chunk, [(i % 50, Bytes(i % 50))]);
            if (i % 20 == 0) stage.MoveTo(RecordKind.Chunk, rows => { foreach (var (position, data) in rows) world[position] = data!; });
        }
        done = true;
        Assert.True(load.Result);
    }
}
