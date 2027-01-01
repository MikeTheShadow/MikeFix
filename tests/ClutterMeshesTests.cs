using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using MikeFix;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;
using Xunit;

namespace MikeFix.Tests;

/// <summary>Clutter must be drawn exactly as in the game, though its mesh is made again each time instead of being kept.</summary>
[Collection("config")]
public class ClutterMeshesTests : IDisposable
{
    readonly Harmony harmony = new("mikefix-tests-clutter");
    readonly bool before = MF.Config.PutAwayClutterMeshes;

    public ClutterMeshesTests()
    {
        MF.Config.PutAwayClutterMeshes = true;
        ClutterMeshesPatch.Apply(harmony);
    }

    public void Dispose()
    {
        harmony.UnpatchAll(harmony.Id);
        MF.Config.PutAwayClutterMeshes = before;
    }

    // Stand-ins ------------------------------------------------------------------------------------------

    public class Stub : DispatchProxy
    {
        public Dictionary<string, object?> Answers = [];
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Answers.TryGetValue(method!.Name, out var answer) ? answer
            : method.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null;
        public static T Of<T>(params (string, object?)[] answers) where T : class
        {
            var stub = Create<T, Stub>();
            foreach (var (name, answer) in answers) ((Stub)(object)stub).Answers["get_" + name] = answer;
            return stub;
        }
    }

    class Clutter : BlockShapeFromAttributes
    {
        public IShapeTypeProps Props = null!;
        public MeshData Shared = null!, SharedFar = null!;
        public override string ClassType => "test";
        public override IEnumerable<IShapeTypeProps> AllTypes => [Props];
        public override void LoadTypes() { }
        public override IShapeTypeProps GetTypeProps(string code, ItemStack stack, BEBehaviorShapeFromAttributes be) => Props;
        public override MeshData GetOrCreateMesh(IShapeTypeProps cprops, ITexPositionSource overrideTexturesource = null!, string overrideTextureCode = null!, bool forLOD2 = false) => forLOD2 ? SharedFar : Shared;
    }

    class Entity : BlockEntity { }
    class OfAMod(BlockEntity entity) : BEBehaviorShapeFromAttributes(entity) { }

    class Mesher : ITerrainMeshPool
    {
        public readonly List<(string Mesh, int Lod)> Drawn = [];
        public void AddMeshData(MeshData data, int lodlevel = 1) => Drawn.Add((Content(data), lodlevel));
        public void AddMeshData(MeshData data, ColorMapData colormapdata, int lodlevel = 1) => throw new NotSupportedException();
        public void AddMeshData(MeshData data, float[] tfMatrix, int lodlevel = 1) => throw new NotSupportedException();
    }

    /// <summary>Every field of a mesh, arrays by content.</summary>
    static string Content(object? data, int depth = 0)
    {
        if (data == null) return "null";
        var type = data.GetType();
        if (data is string || type.IsPrimitive || type.IsEnum) return data is float f ? BitConverter.SingleToInt32Bits(f).ToString() : data.ToString()!;
        if (data is IEnumerable list) return "[" + string.Join(",", list.Cast<object?>().Select(x => Content(x, depth + 1))) + "]";
        if (depth > 3) return type.Name;
        return "{" + string.Join(";", AccessTools.GetDeclaredFields(type).Where(x => !x.IsStatic).Select(x => x.Name + "=" + Content(x.GetValue(data), depth + 1))) + "}";
    }

    static MeshData RandomMesh(Random random)
    {
        int faces = random.Next(1, 20);
        var mesh = new MeshData(faces * 4, faces * 6, false, true, true, true);
        for (int i = 0; i < faces * 4; i++)
        {
            mesh.AddVertexWithFlags(random.NextSingle(), random.NextSingle(), random.NextSingle(), random.NextSingle(), random.NextSingle(), random.Next(), random.Next());
        }
        for (int i = 0; i < faces; i++)
        {
            foreach (int corner in new[] { 0, 1, 2, 0, 2, 3 }) mesh.AddIndex(i * 4 + corner);
            mesh.AddXyzFace((byte)random.Next(7));
            mesh.AddRenderPass((short)random.Next(5));
            mesh.AddColorMapIndex((byte)random.Next(3), (byte)random.Next(3));
        }
        return mesh;
    }

    static readonly ICoreAPI client = Stub.Of<ICoreClientAPI>(("Side", EnumAppSide.Client));
    static MeshData? MeshOf(BEBehaviorShapeFromAttributes piece, string field = "mesh") => (MeshData?)AccessTools.Field(typeof(BEBehaviorShapeFromAttributes), field).GetValue(piece);
    static void Turn(BEBehaviorShapeFromAttributes piece, float y) => AccessTools.PropertySetter(typeof(BEBehaviorShapeFromAttributes), "rotateY").Invoke(piece, [y]);
    /// <summary>What FromTreeAttributes does after a change, if no texture is missing.</summary>
    static void LoadWhenDrawn(BEBehaviorShapeFromAttributes piece) => AccessTools.Field(typeof(BEBehaviorShapeFromAttributes), "loadMeshDuringTesselation").SetValue(piece, true);

    static BEBehaviorShapeFromAttributes Piece(Random random, System.Func<BlockEntity, BEBehaviorShapeFromAttributes>? make = null, bool far = false)
    {
        var block = new Clutter
        {
            Shared = RandomMesh(random), SharedFar = RandomMesh(random), Lod2Shape = far ? new CompositeShape() : null,
            Props = Stub.Of<IShapeTypeProps>(("Rotation", new Vec3f(0, random.Next(3) * 45, 0)), ("RandomizeYSize", random.Next(2) == 0), ("Code", "pot")),
        };
        var entity = new Entity { Pos = new BlockPos(random.Next(1000), random.Next(200), random.Next(1000), 0) };
        var piece = make?.Invoke(entity) ?? new BEBehaviorShapeFromAttributes(entity);
        (piece.Api, piece.clutterBlock, piece.Type) = (client, block, "pot");
        float Some() => random.Next(2) * random.NextSingle() * 6;
        (piece.rotateX, piece.rotateZ, piece.offsetX, piece.offsetY, piece.offsetZ) = (Some(), Some(), Some(), Some(), Some());
        Turn(piece, 0.1f + random.NextSingle());
        AccessTools.Field(typeof(BEBehaviorShapeFromAttributes), "wrenchRotation").SetValue(piece, (ushort)(random.Next(2) * random.Next(0x2000)));
        LoadWhenDrawn(piece);
        return piece;
    }

    static List<(string, int)> Draw(BEBehaviorShapeFromAttributes piece)
    {
        var mesher = new Mesher();
        Assert.True(piece.OnTesselation(mesher, null!));
        return mesher.Drawn;
    }

    // Tests ----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Drawn_the_same_each_time_though_nothing_is_kept(bool far)
    {
        for (int seed = 0; seed < 300; seed++)
        {
            MF.Config.PutAwayClutterMeshes = false;
            var game = Draw(Piece(new Random(seed), far: far));
            MF.Config.PutAwayClutterMeshes = true;
            var piece = Piece(new Random(seed), far: far);
            Assert.Equal(far ? [2, 3] : [1], game.Select(d => d.Item2));
            for (int i = 0; i < 3; i++)
            {
                Assert.Equal(game, Draw(piece));
                Assert.IsType<ClutterMeshesPatch.PutAway>(MeshOf(piece));
                Assert.Equal(far, MeshOf(piece, "lod2mesh") is ClutterMeshesPatch.PutAway);
            }
        }
    }

    [Fact]
    public void Another_turn_shows_only_once_the_game_makes_a_new_mesh()
    {
        var piece = Piece(new Random(1));
        var first = Draw(piece);
        Turn(piece, 3);
        Assert.Equal(first, Draw(piece));
        LoadWhenDrawn(piece);
        var second = Draw(piece);
        Assert.NotEqual(first, second);
        Assert.Equal(second, Draw(piece));
        // As with a wrench, on the main thread. That mesh is kept until the thread that draws chunks makes the next one.
        Turn(piece, 4);
        piece.loadMesh();
        var mesh = MeshOf(piece);
        Assert.IsNotType<ClutterMeshesPatch.PutAway>(mesh);
        Assert.Equal(Content(mesh), Draw(piece).Single().Item1);
        Assert.Same(mesh, MeshOf(piece));
    }

    [Fact]
    public void The_mesh_all_share_and_those_of_mods_stay()
    {
        var plain = Piece(new Random(2));
        (plain.rotateX, plain.rotateZ, plain.offsetX, plain.offsetY, plain.offsetZ) = (0, 0, 0, 0, 0);
        Turn(plain, 0);
        AccessTools.Field(typeof(BEBehaviorShapeFromAttributes), "wrenchRotation").SetValue(plain, (ushort)0);
        ((Clutter)plain.clutterBlock).Props = Stub.Of<IShapeTypeProps>(("Rotation", new Vec3f()));
        Draw(plain);
        Assert.Same(((Clutter)plain.clutterBlock).Shared, MeshOf(plain));

        var ofAMod = Piece(new Random(3), e => new OfAMod(e));
        Draw(ofAMod);
        Assert.IsNotType<ClutterMeshesPatch.PutAway>(MeshOf(ofAMod));
    }

    [Fact]
    public void A_failure_while_drawing_is_passed_on_and_the_next_drawing_is_right()
    {
        var piece = Piece(new Random(4), far: true);
        Assert.Throws<NullReferenceException>(() => piece.OnTesselation(null!, null!));
        var drawn = Draw(piece);
        Assert.Equal(drawn, Draw(piece));
        Draw(Piece(new Random(7)));
        Assert.Equal(drawn, Draw(piece));
    }

    [Fact]
    public void Switched_off_it_stays_as_in_the_game_and_what_was_put_away_still_comes_back()
    {
        var piece = Piece(new Random(5));
        var drawn = Draw(piece);
        MF.Config.PutAwayClutterMeshes = false;
        for (int i = 0; i < 3; i++) Assert.Equal(drawn, Draw(piece));
        Assert.IsNotType<ClutterMeshesPatch.PutAway>(MeshOf(piece));
    }

    [Fact]
    public void Two_threads_may_draw_the_same_piece()
    {
        var piece = Piece(new Random(6), far: true);
        var drawn = Draw(piece);
        Parallel.For(0, 2000, new ParallelOptions { MaxDegreeOfParallelism = 4 }, _ => Assert.Equal(drawn, Draw(piece)));
        Assert.IsType<ClutterMeshesPatch.PutAway>(MeshOf(piece));
    }
}
