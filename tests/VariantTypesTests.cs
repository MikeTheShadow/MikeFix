using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.ServerMods.NoObf;
using Xunit;
using Variant = Vintagestory.API.Datastructures.OrderedDictionary<string, string>;

namespace MikeFix.Tests;

public class VariantTypesTests
{
    static readonly MethodInfo solve = AccessTools.Method(typeof(RegistryObjectType), "solveByType");

    /// <summary>What the game makes of it: the text of the resolved JSON, or the exception.</summary>
    internal static string Game(JToken source, string path, Variant variant)
    {
        var copy = source.DeepClone();
        try { solve.Invoke(null, [copy, path, variant]); }
        catch (TargetInvocationException e) { return "threw " + e.InnerException!.GetType().Name; }
        return copy.ToString(Formatting.None);
    }

    internal static string Ours(JToken source, string path, Variant variant)
    {
        try { return VariantJson.Resolve(source, path, variant).ToString(Formatting.None); }
        catch (Exception e) { return "threw " + e.GetType().Name; }
    }

    static Variant V(params string[] kv) { var v = new Variant(); for (int i = 0; i < kv.Length; i += 2) v[kv[i]] = kv[i + 1]; return v; }

    [Theory]
    [InlineData("{a:1,b:{c:'{rock}'}}")]
    [InlineData("{shapeByType:{'*-basalt':{base:'x{rock}'},'*':{base:'y'}},z:1}")]
    [InlineData("{shape:{base:'q',r:1},shapeByType:{'*-basalt':{base:'x{rock}'}},z:1}")]
    [InlineData("{shape:3,shapeByType:{'*-basalt':{base:'x'}},z:1}")]
    [InlineData("{shape:{a:1},shapeByType:{'*-basalt':5},z:1}")]
    [InlineData("{shape:{a:[1,2]},shapeByType:{'*':{a:[3]}},z:1}")]
    [InlineData("{shapebytype:{'*-granite':1},z:1}")]
    [InlineData("{shapeByType:{'*-basalt':{innerByType:{'rock-*':'{type}-{rock|other}','*':2},k:null}}}")]
    [InlineData("{a:[{bByType:{'*':['{rock}',{cByType:{'*':1.50}}]}},true,null]}")]
    [InlineData("{aByTypeByType:{'*':{'*':7}}}")]
    [InlineData("{a:{xByType:{'*':1}},aByType:{'*':{xByType:{'*-basalt':2},y:'{nope}'}}}")]
    [InlineData("{shapeByType:5}")]
    [InlineData("{shapeByType:{'*':1},shapebytype:{'*':2}}")]
    [InlineData("{shapeByType:{'*':1},ShapeByType:{'*':2}}")]
    [InlineData("{a:'{{rock}}',b:'{rock',c:'rock}',d:'{a|b|rock}{type}',e:'{rocky}',f:'{ rock}'}")]
    public void Resolves_like_the_game(string json)
    {
        var source = JToken.Parse(json);
        var before = source.ToString();
        var variant = V("type", "rock", "rock", "basalt");
        Assert.Equal(Game(source, "rock-basalt", variant), Ours(source, "rock-basalt", variant));
        Assert.Equal(before, source.ToString());
    }

    [Theory]
    [InlineData("a.b", "x")]
    [InlineData("rock", "$0y")]
    [InlineData("rock", "")]
    [InlineData("ro-ck", "x")]
    public void Fills_unusual_names_and_values_like_the_game(string name, string value)
    {
        foreach (var text in new[] { "{a.b}{axb}", "{rock}-{x|rock}-{rock|x}-{x|rock|y}-{|rock}", "{ro-ck}", "{a|b}", "no" })
            Assert.Equal(RegistryObject.FillPlaceHolder(text, name, value), Placeholders.Fill(text, name, value));
    }
}
