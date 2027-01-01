using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.Common;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class VariantTypesTests
{
    static readonly Harmony harmony = new("mikefix-tests-variants");
    static VariantTypesTests()
    {
        harmony.Patch(AccessTools.Method(typeof(ModRegistryObjectTypeLoader), "GatherVariantsAndPopulate"), prefix: new HarmonyMethod(typeof(TypeLoadingPatch), "GatherPrefix"));
        harmony.Patch(AccessTools.Method(typeof(ModRegistryObjectTypeLoader), "LoadBaseTypes"), transpiler: new HarmonyMethod(typeof(ParallelJson), "Transpiler"), finalizer: new HarmonyMethod(typeof(ParallelJson), "Forget"));
    }

    sealed class Errors : LoggerBase
    {
        public readonly List<string> Lines = [];
        protected override void LogImpl(EnumLogType type, string format, params object[] args)
        {
            lock (Lines) if (type is EnumLogType.Error or EnumLogType.Warning) Lines.Add(string.Format(format, args));
        }
    }

    internal static T Proxy<T>(params (string Name, object? Value)[] values) where T : class
    {
        var proxy = DispatchProxy.Create<T, MemorySaversTests.Answers>();
        foreach (var (name, value) in values) ((MemorySaversTests.Answers)(object)proxy).Values[name] = value;
        return proxy;
    }

    static (ModRegistryObjectTypeLoader Loader, Errors Log) Loader(List<IAsset>? files = null)
    {
        var log = new Errors();
        var api = Proxy<ICoreServerAPI>(("get_Logger", log), ("get_Server", Proxy<IServerAPI>(("get_Logger", log))), ("get_World", Proxy<IServerWorldAccessor>(("get_Logger", log))),
            ("get_Assets", Proxy<IAssetManager>(("GetMany", files))));
        var loader = new ModRegistryObjectTypeLoader { worldProperties = [], worldPropertiesVariants = [] };
        AccessTools.Field(typeof(ModRegistryObjectTypeLoader), "api").SetValue(loader, api);
        return (loader, log);
    }

    static List<string> Variants(string extra, bool ours)
    {
        MF.Config.SpeedUpTypeLoading = ours;
        try
        {
            var (loader, log) = Loader();
            var type = new ItemType();
            string states = string.Join(",", Enumerable.Range(0, 130).Select(i => $"'s{i}'").Append("'basalt'"));
            AccessTools.Method(typeof(RegistryObjectType), "CreateBasetype").Invoke(type, [Proxy<ICoreServerAPI>(), "rock.json", "test", JObject.Parse($"{{code:'rock',variantgroups:[{{code:'rock',states:[{states}]}},{{code:'kind',states:['a','b']}}],{extra}}}")]);
            var found = new List<RegistryObjectType>();
            try { AccessTools.Method(typeof(ModRegistryObjectTypeLoader), "GatherVariantsAndPopulate").Invoke(loader, [type, found]); }
            catch (TargetInvocationException e) { return ["threw " + e.InnerException!.GetType().Name]; }
            return [.. found.Cast<ItemType>().Select(t => $"{t.Code} {string.Join(',', t.Variant.Select(v => v.Key + "=" + v.Value))} {t.MaxStackSize} {t.Durability} {t.Shape?.Base} {t.Attributes?.Token?.ToString(Formatting.None)} {t.Enabled}"), .. log.Lines.Where(l => !l.StartsWith("[MikeFix]")).Select(l => l.Split('\n')[0]).Order()];
        }
        finally { MF.Config.SpeedUpTypeLoading = true; }
    }

    [Theory]
    [InlineData("maxstacksize:5", 262)]
    [InlineData("attributes:{x:1,y:[1,{z:'a'}]}", 262)] // nothing differs between the variants, so they all read the same JSON
    [InlineData("shape:{base:'x{rock}'},attributes:{a:'{rock}-{kind}',b:'{nope}',c:'{x|rock}'}", 262)]
    [InlineData("shapeByType:{'*-basalt-*':{base:'b'},'*-a':{base:'y'}},durabilityByType:{'*-s1*-b':7,'*':3}", 262)]
    [InlineData("shape:{base:'q'},shapeByType:{'*-basalt-*':{base:'x{rock}'}}", 262)]
    [InlineData("attributes:{a:[{bByType:{'*':['{rock}',{cByType:{'*':1.50}}]}},true,null],nByType:{'*-a':{mByType:{'rock-*':'{kind}'}}}}", 262)]
    [InlineData("enabledByType:{'*-a':false}", 131)]
    [InlineData("enabled:true,enabledByType:{'*-s1*':false}", 180)]
    [InlineData("shapeByType:5", 262)]
    [InlineData("durability:'much'", 262)]
    [InlineData("enabledByType:{'*-a':'what'}", -1)]
    public void Variants_are_the_same_as_the_games(string extra, int count)
    {
        var games = Variants(extra, ours: false);
        Assert.Equal(games, Variants(extra, ours: true));
        if (count >= 0) Assert.Equal(count, games.Count(l => l.StartsWith("test:")));
        else Assert.StartsWith("threw", Assert.Single(games));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Files_are_parsed_as_the_game_does(bool ours)
    {
        MF.Config.SpeedUpTypeLoading = ours;
        try
        {
            List<IAsset> files = [];
            void Add(string path, string text) => files.Add(new Asset(System.Text.Encoding.UTF8.GetBytes(text), new AssetLocation("test", path), null));
            for (int i = 0; i < 40; i++) Add($"blocktypes/n{i}.json", $"{{code:'n{i}'}}");
            Add("blocktypes/broken.json", "{code:");
            Add("blocktypes/notes.txt", "{code:");
            Add("blocktypes/last.json", "{code:'last'}");
            var (loader, log) = Loader(files);
            AccessTools.Method(typeof(ModRegistryObjectTypeLoader), "LoadBaseTypes").Invoke(loader, null);
            foreach (var kind in new[] { "itemTypes", "blockTypes", "entityTypes" })
            {
                var types = (Dictionary<AssetLocation, RegistryObjectType>)AccessTools.Field(typeof(ModRegistryObjectTypeLoader), kind).GetValue(loader)!;
                Assert.Equal([.. Enumerable.Range(0, 40).Select(i => $"test:n{i}"), "test:last"], types.Values.Select(t => t.Code.ToString()));
            }
            Assert.Equal(3, log.Lines.Count(l => l.Contains("blocktypes/broken.json")));
            Assert.DoesNotContain(log.Lines, l => l.Contains("notes"));
            Assert.Equal(ours, ParallelJson.GetAssets(Proxy<IAssetManager>(("GetMany", files)), "", "", true).Count(f => f.Location.Path.EndsWith("n1.json") && !ReferenceEquals(ParallelJson.Parsed(f, null), ParallelJson.Parsed(f, null))) == 1 && Kept(files[0]));
        }
        finally { MF.Config.SpeedUpTypeLoading = true; ParallelJson.Forget(); }

        // Whether the file has been parsed in advance.
        static bool Kept(IAsset file) => ((Dictionary<IAsset, JObject>?)AccessTools.Field(typeof(ParallelJson), "parsedFiles").GetValue(null))?.ContainsKey(file) == true;
    }

    [Theory]
    [InlineData("a.b", "x")]
    [InlineData("rock", "$0y")]
    [InlineData("rock", "")]
    [InlineData("ro-ck", "x")]
    public void Fills_unusual_names_and_values_like_the_game(string name, string value)
    {
        foreach (var text in new[] { "{a.b}{axb}", "{rock}-{x|rock}-{rock|x}-{x|rock|y}-{|rock}", "{ro-ck}", "{a|b}", "no" })
            Assert.Equal(RegistryObject.FillPlaceHolder(text, name, value), Placeholders.TryFill(text, name, value, out var ours) ? ours : RegistryObject.FillPlaceHolder(text, name, value));
    }
}
