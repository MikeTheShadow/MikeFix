using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;
using Vintagestory.API.Client.Tesselation;
using Vintagestory.GameContent;

namespace MikeFix;

/// <summary>
/// What the game needs to know before it can build the mesh of a chunk: the blocks, fluids and light of the chunk and
/// of a layer one block thick around it, and which faces are visible. Gives the same result as the game's
/// BuildExtendedChunkData, CalculateVisibleFaces and CalculateVisibleFaces_Fluids for a whole chunk, but
/// can run on any thread and reads whole rows where the game asks for every block by itself.
/// </summary>
internal sealed class ChunkSnapshot
{
    const int Chunk = 32, Wide = Chunk + 2, First = (Wide + 1) * Wide + 1;
    public const int Cells = Wide * Wide * Wide, Inner = Chunk * Chunk * Chunk;

    static readonly AccessTools.FieldRef<ChunkDataLayer, int[][]?> planesOf = AccessTools.FieldRefAccess<ChunkDataLayer, int[][]?>("dataBits");
    static readonly AccessTools.FieldRef<ChunkDataLayer, int> bitsOf = AccessTools.FieldRefAccess<ChunkDataLayer, int>("bitsize");
    static readonly Type clientData = AccessTools.TypeByName("Vintagestory.Client.NoObf.ClientChunkData");
    static readonly AccessTools.FieldRef<object, int[][]?> oldLightOf = AccessTools.FieldRefAccess<int[][]?>(clientData, "light2");
    static readonly AccessTools.FieldRef<object, FastRWLock> oldLightLockOf = AccessTools.FieldRefAccess<FastRWLock>(clientData, "light2Lock");

    public readonly Block[] Blocks = new Block[Cells], Fluids = new Block[Cells];
    public readonly int[] Light = new int[Cells];
    public readonly byte[] Faces = new byte[Inner], FluidFaces = new byte[Inner];
    /// <summary>What the game's methods return: whether there is any block or fluid at all.</summary>
    public bool AnyBlocks, AnyFluids;

    Block[] blockTable = [];
    int[] lightTable = [];

    /// <summary>Reads one of the 27 chunks. The caller makes sure that its data isn't freed meanwhile.</summary>
    /// <param name="index">Position in the game's list of neighbours: x, then y, then z.</param>
    /// <param name="blockCount">Blocks from here on belong to mods that are gone and count as air.</param>
    public void Read(int index, ChunkData data, Block[] blocks, int blockCount, ColorUtil.LightUtil light)
    {
        int x = index / 9 - 1, y = index / 3 % 3 - 1, z = index % 3 - 1;
        var air = blocks[0];

        Block Find(int id) => (id < blockCount ? blocks[id] : air) ?? air;
        ReadBlocks(data.blocksLayer, Find, air, Blocks, x, y, z);
        ReadBlocks(data.fluidsLayer, Find, air, Fluids, x, y, z);
        ReadLight(data, light, x, y, z);
    }

    void ReadBlocks(BlockChunkDataLayer? layer, System.Func<int, Block> find, Block air, Block[] target, int x, int y, int z)
    {
        if (layer == null)
        {
            Fill(target, air, x, y, z);
            return;
        }
        ref var guard = ref layer.readWriteLock; // a struct: a copy would lock nothing
        guard.AcquireReadLock();
        try
        {
            if (layer.palette is { } palette && bitsOf(layer) is > 0 and var bits)
            {
                MakeTable(ref blockTable, palette, layer.paletteCount, bits, find, air);
                Decode(planesOf(layer)!, bits, blockTable, target, x, y, z);
            }
            else Fill(target, air, x, y, z);
        }
        finally { guard.ReleaseReadLock(); }
    }

    void ReadLight(ChunkData data, ColorUtil.LightUtil light, int x, int y, int z)
    {
        int Color(int value) => light.ToRgba((ushort)value, (value >> 16) & 7);

        // While light is being recalculated, the game shows the old light from a second set of data.
        ref var oldGuard = ref oldLightLockOf(data);
        oldGuard.AcquireReadLock();
        try
        {
            if (oldLightOf(data) is { } old)
            {
                var palette = data.lightLayer?.palette;
                if (palette == null) Fill(Light, Color(0), x, y, z);
                else if (old.Length == 0) Fill(Light, Color(palette[0]), x, y, z);
                else
                {
                    MakeTable(ref lightTable, palette, palette.Length, old.Length, Color, Color(0));
                    Decode(old, old.Length, lightTable, Light, x, y, z);
                }
                return;
            }
        }
        finally { oldGuard.ReleaseReadLock(); }

        if (data.lightLayer is not { } layer)
        {
            Fill(Light, Color(0), x, y, z);
            return;
        }
        ref var guard = ref layer.readWriteLock;
        guard.AcquireReadLock();
        try
        {
            if (layer.palette is { } palette && bitsOf(layer) is > 0 and var bits)
            {
                MakeTable(ref lightTable, palette, layer.paletteCount, bits, Color, Color(0));
                Decode(planesOf(layer)!, bits, lightTable, Light, x, y, z);
            }
            else Fill(Light, Color(0), x, y, z);
        }
        finally { guard.ReleaseReadLock(); }
    }

    static void MakeTable<T>(ref T[] table, int[] palette, int count, int bits, System.Func<int, T> find, T none)
    {
        int size = 1 << bits;
        if (table.Length < size) table = new T[size];
        count = Math.Min(Math.Min(count, palette.Length), size);
        for (int i = 0; i < count; i++) table[i] = find(palette[i]);
        Array.Fill(table, none, count, size - count);
    }

    /// <summary>The part of a neighbour that lies within the snapshot along one axis.</summary>
    static (int From, int To) Part(int side) => side switch { < 0 => (Chunk - 1, Chunk), 0 => (0, Chunk), _ => (0, 1) };

    static int Target(int y, int z, int sideX, int sideY, int sideZ) =>
        ((y + sideY * Chunk) * Wide + z + sideZ * Chunk) * Wide + First + sideX * Chunk;

    static void Fill<T>(T[] target, T value, int sideX, int sideY, int sideZ)
    {
        var (fromX, toX) = Part(sideX);
        var (fromY, toY) = Part(sideY);
        var (fromZ, toZ) = Part(sideZ);
        for (int y = fromY; y < toY; y++)
            for (int z = fromZ; z < toZ; z++)
                Array.Fill(target, value, Target(y, z, sideX, sideY, sideZ) + fromX, toX - fromX);
    }

    /// <summary>The game stores a number for each block, spread over planes: one bit per block, 32 blocks along x per int.</summary>
    static void Decode<T>(int[][] planes, int bits, T[] table, T[] target, int sideX, int sideY, int sideZ)
    {
        var (fromX, toX) = Part(sideX);
        var (fromY, toY) = Part(sideY);
        var (fromZ, toZ) = Part(sideZ);
        Span<int> row = stackalloc int[bits];
        for (int y = fromY; y < toY; y++)
        {
            for (int z = fromZ; z < toZ; z++)
            {
                int word = y * Chunk + z, all = 0, at = Target(y, z, sideX, sideY, sideZ);
                bool same = true;
                for (int b = 0; b < bits; b++)
                {
                    int w = row[b] = planes[b][word];
                    if (w == -1) all |= 1 << b;
                    else if (w != 0) same = false;
                }
                if (same)
                {
                    Array.Fill(target, table[all], at + fromX, toX - fromX);
                    continue;
                }
                if (sideX == 0 && bits <= 8)
                {
                    var cells = target.AsSpan(at, Chunk); // unlike the array, doesn't check the type of every element
                    for (int x = 0; x < Chunk; x += 8)
                    {
                        ulong numbers = 0;
                        for (int b = 0; b < row.Length; b++) numbers |= Spread((byte)(row[b] >> x)) << b;
                        for (int i = 0; i < 8; i++, numbers >>= 8) cells[x + i] = table[(byte)numbers];
                    }
                    continue;
                }
                for (int x = fromX; x < toX; x++)
                {
                    int number = 0;
                    for (int b = row.Length - 1; b >= 0; b--) number = number << 1 | ((row[b] >> x) & 1);
                    target[at + x] = table[number];
                }
            }
        }
    }

    /// <summary>Makes a byte of 0 or 1 out of each bit.</summary>
    static ulong Spread(byte bits) =>
        ((bits * 0x0101010101010101UL & 0x8040201008040201UL) + 0x7F7F7F7F7F7F7F7FUL) >> 7 & 0x0101010101010101UL;

    // Visible faces -------------------------------------------------------------------------------------

    /// <summary>
    /// Fills in the visible faces. False if that takes code of a block that may do more than look at itself: it was
    /// written for the game's own thread, so the faces are left to that.
    /// </summary>
    public bool FindFaces(Block air) => FindFluidFaces(air) && FindBlockFaces(air);

    // The two methods below follow the game's line by line, so that they can be compared after an update.

    bool FindBlockFaces(Block air)
    {
        var blocks = Blocks;
        var moves = TileSideEnum.MoveIndex;
        AnyBlocks = false;
        for (int y = 0; y < Chunk; y++)
        {
            for (int z = 0; z < Chunk; z++)
            {
                int row = (y * Wide + z) * Wide + First, inner = (y * Chunk + z) * Chunk;
                for (int x = 0; x < Chunk; x++)
                {
                    var block = blocks[row + x];
                    if (block == air)
                    {
                        Faces[inner + x] = 0;
                        continue;
                    }
                    AnyBlocks = true;
                    int at = row + x, faces = 0;
                    var cull = block.FaceCullMode;
                    var opaque = block.SideOpaque;
                    for (int side = 5; side >= 0; side--)
                    {
                        faces <<= 1;
                        var other = blocks[at + moves[side]];
                        int opposite = TileSideEnum.GetOpposite(side);
                        bool covered = other.SideOpaque[opposite];
                        if (side == 4 && covered && other.DrawType == EnumDrawType.JSONAndSnowLayer)
                        {
                            if (!Harmless.Of(block).AllowSnowCoverage) return false;
                            if (!block.AllowSnowCoverage(null, null)) covered = false;
                        }
                        bool visible = false;
                        switch (cull)
                        {
                            case EnumFaceCullMode.Default:
                                visible = !covered || (!opaque[side] && block.DrawType != EnumDrawType.JSON && block.DrawType != EnumDrawType.JSONAndSnowLayer);
                                break;
                            case EnumFaceCullMode.NeverCull:
                                visible = true;
                                break;
                            case EnumFaceCullMode.Merge:
                                visible = other != block && (!opaque[side] || !covered);
                                break;
                            case EnumFaceCullMode.Collapse:
                                visible = (other == block && side is 4 or 0 or 3) || (other != block && (!opaque[side] || !covered));
                                break;
                            case EnumFaceCullMode.MergeMaterial:
                                visible = !block.SideSolid[side] || (other.BlockMaterial != block.BlockMaterial && (!opaque[side] || !covered)) || !other.SideSolid[opposite];
                                break;
                            case EnumFaceCullMode.CollapseMaterial:
                                visible = other.BlockMaterial == block.BlockMaterial ? side is 0 or 3 : !covered || (side < 4 && !opaque[side]);
                                break;
                            case EnumFaceCullMode.Liquid:
                                if (other.BlockMaterial == block.BlockMaterial) break;
                                if (side == 4) visible = true;
                                else
                                {
                                    if (!Harmless.Of(other).SideIsSolid) return false;
                                    visible = !other.SideIsSolid(null, opposite);
                                }
                                break;
                            case EnumFaceCullMode.Callback:
                                if (!Harmless.Of(block).ShouldMergeFace) return false;
                                visible = !block.ShouldMergeFace(side, other, inner + x);
                                break;
                            case EnumFaceCullMode.MergeSnowLayer:
                                int below = at + moves[side] - Wide * Wide;
                                if (side == 4) visible = true;
                                else if (!covered && side == 5) visible = true;
                                else
                                {
                                    if (!covered)
                                    {
                                        if (!Harmless.Of(other).GetSnowLevel || !Harmless.Of(block).GetSnowLevel) return false;
                                        visible = other.GetSnowLevel(null) < block.GetSnowLevel(null);
                                    }
                                    if (!visible && other.DrawType == EnumDrawType.JSONAndSnowLayer && below >= 0 && below < blocks.Length)
                                    {
                                        if (!Harmless.Of(blocks[below]).AllowSnowCoverage) return false;
                                        visible = !blocks[below].AllowSnowCoverage(null, null);
                                    }
                                }
                                break;
                            case EnumFaceCullMode.FlushExceptTop:
                                visible = side == 4 || ((side == 5 || other != block) && !covered);
                                break;
                            case EnumFaceCullMode.Stairs:
                                visible = (!covered && (other != block || block.SideOpaque[side])) || side == 4;
                                break;
                        }
                        if (visible) faces++;
                    }
                    if (block.DrawType == EnumDrawType.JSONAndWater) faces |= 0x40;
                    Faces[inner + x] = (byte)faces;
                }
            }
        }
        return true;
    }

    bool FindFluidFaces(Block air)
    {
        var fluids = Fluids;
        var moves = TileSideEnum.MoveIndex;
        AnyFluids = false;
        for (int y = 0; y < Chunk; y++)
        {
            for (int z = 0; z < Chunk; z++)
            {
                int row = (y * Wide + z) * Wide + First, inner = (y * Chunk + z) * Chunk;
                for (int x = 0; x < Chunk; x++)
                {
                    var fluid = fluids[row + x];
                    if (fluid == air)
                    {
                        FluidFaces[inner + x] = 0;
                        continue;
                    }
                    AnyFluids = true;
                    int at = row + x, faces = 0;
                    bool liquid = fluid.FaceCullMode == EnumFaceCullMode.Liquid;
                    for (int side = 5; side >= 0; side--)
                    {
                        faces <<= 1;
                        var other = fluids[at + moves[side]];
                        if (!liquid)
                        {
                            if (!Harmless.Of(fluid).ShouldMergeFace) return false;
                            if (!fluid.ShouldMergeFace(side, other, inner + x)) faces++;
                        }
                        else if (other.BlockMaterial == fluid.BlockMaterial) { }
                        else if (side == 4) faces++;
                        else
                        {
                            var solid = Blocks[at + moves[side]];
                            if (!Harmless.Of(solid).SideIsSolid) return false;
                            if (!solid.SideIsSolid(null, TileSideEnum.GetOpposite(side))) faces++;
                        }
                    }
                    FluidFaces[inner + x] = (byte)faces;
                }
            }
        }
        return true;
    }

    /// <summary>
    /// Which of a block's methods only look at the block itself, so that they can run on any thread and need no
    /// position. That is the game's own basic code, unless a mod has patched it.
    /// </summary>
    sealed class Harmless
    {
        static readonly ConditionalWeakTable<Block, Harmless> known = new();
        static readonly Type[] merging = [typeof(Block), typeof(BlockSnow), typeof(BlockLakeIce), typeof(BlockGlacierIce)];

        public readonly bool AllowSnowCoverage, ShouldMergeFace, SideIsSolid, GetSnowLevel;

        public static Harmless Of(Block block) => known.GetValue(block, b => new Harmless(b));

        Harmless(Block block)
        {
            var type = block.GetType();
            AllowSnowCoverage = Plain(type, nameof(Block.AllowSnowCoverage), [typeof(IWorldAccessor), typeof(BlockPos)], typeof(Block));
            ShouldMergeFace = Plain(type, nameof(Block.ShouldMergeFace), [typeof(int), typeof(Block), typeof(int)], merging);
            GetSnowLevel = Plain(type, nameof(Block.GetSnowLevel), [typeof(BlockPos)], typeof(Block));
            SideIsSolid = Plain(type, nameof(Block.SideIsSolid), [typeof(BlockPos), typeof(int)], typeof(Block), typeof(BlockGeneric))
                && block.BlockBehaviors.OfType<StrongBlockBehavior>().All(b =>
                    Plain(b.GetType(), nameof(Block.SideIsSolid), [typeof(BlockPos), typeof(int), typeof(EnumHandling).MakeByRefType()], typeof(StrongBlockBehavior)));
        }

        static bool Plain(Type type, string name, Type[] parameters, params Type[] fine)
        {
            var method = type.GetMethod(name, BindingFlags.Public | BindingFlags.Instance, parameters);
            // An override may call the method it replaces, and a mod may have patched either. Seen from a class that only inherits
            // it, the same method counts as a different one, for which no patches are known.
            for (var declared = method; declared != null; declared = Overridden(declared))
            {
                if (!fine.Contains(declared.DeclaringType)) return false;
                if (Harmony.GetPatchInfo(declared.GetDeclaredMember()) == null) continue;
                StepAside.NotePatched(nameof(MikeFixConfig.PrepareChunkMeshesInParallel), declared.GetDeclaredMember());
                return false;
            }
            return method != null;
        }

        static MethodInfo? Overridden(MethodInfo method)
        {
            if (method.GetBaseDefinition() == method) return null;
            return method.DeclaringType!.BaseType!.GetMethod(method.Name, BindingFlags.Public | BindingFlags.Instance, [.. method.GetParameters().Select(p => p.ParameterType)]);
        }
    }
}
