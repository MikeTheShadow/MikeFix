using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.GameContent;
using Xunit;

namespace MikeFix.Tests;

/// <summary>Shelves and cabinets get their boxes from a table of ours. They have to be the same as the game's, and listen to the same events.</summary>
[Collection("config")]
public class DisplayBlockTests
{
    const string Folder = "survival/shapes/block/wood/";
    static readonly MethodInfo onLoaded = AccessTools.Method(typeof(BlockBehaviorDisplay), nameof(BlockBehaviorDisplay.OnLoaded));

    /// <summary>Counts what is called, and which events get a listener.</summary>
    public class Counts : DispatchProxy
    {
        public readonly List<string> Calls = [];
        public readonly Dictionary<string, object?> Values = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            lock (Calls) Calls.Add(method!.Name);
            return Values.GetValueOrDefault(method.Name);
        }
    }

    static T Proxy<T>(params (string Name, object? Value)[] values) where T : class
    {
        var proxy = DispatchProxy.Create<T, Counts>();
        foreach (var (name, value) in values) ((Counts)(object)proxy).Values[name] = value;
        return proxy;
    }

    public class OneFile : DispatchProxy
    {
        public IAsset File = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            "Get" when method.IsGenericMethod => File.ToObject<Shape>(),
            "Get" or "TryGet" => File,
            _ => throw new NotSupportedException(method.Name)
        };
    }

    static (string[] Boxes, string[] Surfaces, string[] Events) Load(string shape, int divisions, bool ours)
    {
        var location = new AssetLocation("game", "shapes/block/wood/" + shape);
        var assets = DispatchProxy.Create<IAssetManager, OneFile>();
        ((OneFile)(object)assets).File = new Vintagestory.Common.Asset(System.IO.File.ReadAllBytes(System.IO.Path.Combine(GameFolder.Path, "assets", Folder + shape)), location, null);
        var events = Proxy<IClientEventAPI>();
        var api = Proxy<ICoreClientAPI>(("get_Assets", assets), ("get_Event", events), ("get_Side", EnumAppSide.Client));
        var block = new Block { Shape = new CompositeShape { Base = new AssetLocation("game", "block/wood/" + shape[..^5]) } };
        var display = new BlockBehaviorDisplay(block);
        display.Initialize(JsonObject.FromJson($"{{maxXDivisions:{divisions},maxZDivisions:{divisions}}}"));

        MF.Config.SpeedUpShapeLoading = ours;
        try
        {
            bool games = (bool)AccessTools.Method(typeof(ShapeLoadingPatch), "DisplayOnLoadedPrefix").Invoke(null, [display, api])!;
            Assert.Equal(!ours, games);
            if (games) onLoaded.Invoke(display, [api]);
        }
        finally { MF.Config.SpeedUpShapeLoading = true; }
        return ([.. display.SelectionBoxes.Select(b => $"{b.Id} {b.X1:R} {b.Y1:R} {b.Z1:R} {b.X2:R} {b.Y2:R} {b.Z2:R}")],
            [.. display.PlacementSurfaces.Select(s => $"{s.ElementName} {s.Index} {s.Size.Width} {s.Size.Height} {s.Size.Length} {s.VoxelPosition} {s.DisplayCategory}")],
            [.. ((Counts)(object)events).Calls]);
    }

    [Theory]
    [InlineData("shelf.json", 32)]
    [InlineData("shelf.json", 3)]
    [InlineData("cabinet/1block/bottom.json", 32)]
    [InlineData("cabinet/1block/topbottom.json", 7)]
    public void Display_blocks_are_set_up_as_the_game_does(string shape, int divisions)
    {
        var game = Load(shape, divisions, ours: false);
        Assert.NotEmpty(game.Boxes);
        Assert.NotEmpty(game.Events);
        for (int i = 0; i < 2; i++) // the second time from the table
        {
            var own = Load(shape, divisions, ours: true);
            Assert.Equal(game.Boxes, own.Boxes);
            Assert.Equal(game.Surfaces, own.Surfaces);
            Assert.Equal(game.Events, own.Events);
        }
    }
}
