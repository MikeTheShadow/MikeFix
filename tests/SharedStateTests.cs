using System.Reflection.Emit;
using System.Reflection;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Xunit;

namespace MikeFix.Tests;

public class SharedStateTests
{
    // Fine ---------------------------------------------------------------------------------------------

    class Plain(Block block) : BlockBehavior(block);
    class PlainBlock : Block { public List<string> Names = ["a"]; public string Kind = Constants.Kind; }
    static class Constants { public static readonly string Kind = "kind"; }

    class Reads(Block block) : BlockBehavior(block)
    {
        float size; string[] codes = []; AssetLocation? sound; Settings? settings;
        public override void Initialize(JsonObject properties)
        {
            base.Initialize(properties);
            size = properties["size"].AsFloat(1) * Scale();
            codes = properties["codes"].AsArray<string>([]).Where(c => c.Length > 1).Select(c => c + size).ToArray();
            sound = new AssetLocation(properties["sound"].AsString("game:x"));
            settings = properties.AsObject<Settings>();
        }
        protected virtual float Scale() => 2;
    }
    class Settings { public int Count { get; set; } public Dictionary<string, Inner[]> Inner = []; }
    class Inner { public float? Value; public AssetLocation? Code; }
    class CallsItself(Block block) : BlockBehavior(block)
    {
        int n;
        public override void Initialize(JsonObject properties) => n = Down(5);
        int Down(int i) => i == 0 ? 0 : Down(i - 1);
    }

    [Theory]
    [InlineData(typeof(Plain))]
    [InlineData(typeof(PlainBlock))]
    [InlineData(typeof(Reads))]
    [InlineData(typeof(CallsItself))]
    public void A_class_that_only_reads_its_properties_is_fine(Type type)
    {
        var shared = new SharedState(_ => false);
        Assert.True(shared.Untouched(type), shared.Why);
    }

    // Not fine -----------------------------------------------------------------------------------------

    static int count;
    static readonly Dictionary<string, int> cache = [];
    static Action? changed;

    class Counts : Block { public int Number = count++; }
    class DerivedFromCounts : Counts;
    class Caches(Block block) : BlockBehavior(block) { public override void Initialize(JsonObject properties) => cache["a"] = 1; }
    class ReadsCache(Block block) : BlockBehavior(block) { int n; public override void Initialize(JsonObject properties) => n = cache.Count; }
    class ByRef(Block block) : BlockBehavior(block) { public override void Initialize(JsonObject properties) => Interlocked.Increment(ref count); }
    class Deep(Block block) : BlockBehavior(block)
    {
        public override void Initialize(JsonObject properties) => One();
        void One() => Two();
        static void Two() => count = 1;
    }
    class OverridesScale(Block block) : Reads(block) { protected override float Scale() => count++; }
    class InLambda(Block block) : BlockBehavior(block) { int n; public override void Initialize(JsonObject properties) => n = new[] { 1, 2 }.Sum(i => i + count++); }
    class InIterator(Block block) : BlockBehavior(block)
    {
        int n;
        public override void Initialize(JsonObject properties) => n = Numbers().Sum();
        static IEnumerable<int> Numbers() { yield return count++; }
    }
    class Raises(Block block) : BlockBehavior(block) { public override void Initialize(JsonObject properties) => changed?.Invoke(); }
    class Translates(Block block) : BlockBehavior(block) { string? s; public override void Initialize(JsonObject properties) => s = Lang.Get("a"); }
    class ReadsData(Block block) : BlockBehavior(block) { Counting? c; public override void Initialize(JsonObject properties) => c = properties.AsObject<Counting>(); }
    class Counting { public int A { get => 1; set => count = value; } }
    class ReadsNestedData(Block block) : BlockBehavior(block) { Dictionary<string, Outer[]>? c; public override void Initialize(JsonObject properties) => c = properties.AsObject<Dictionary<string, Outer[]>>(); }
    class Outer { public List<Counting> Many = []; }
    class ThroughInterface(Block block) : BlockBehavior(block) { IList? list; public override void Initialize(JsonObject properties) => (list as IDo)?.Do(); }
    interface IDo { void Do(); }
    class InStaticConstructor : Block { public string S = Loader.Name; }
    static class Loader { public static readonly string Name; static Loader() { Name = "a"; cache.Clear(); } }
    abstract class Overridden(Block block) : BlockBehavior(block)
    {
        protected Overridden? other;
        public virtual void Touch() { }
        public void TouchToo() => Touch();
    }
    class AsksAnother(Block block) : Overridden(block) { public override void Initialize(JsonObject properties) => other?.Touch(); }
    class AsksAnotherIndirectly(Block block) : Overridden(block) { public override void Initialize(JsonObject properties) => other?.TouchToo(); }
    class AsksAnotherOrItself(Block block) : Overridden(block) { public override void Initialize(JsonObject properties) => (other ?? this).Touch(); }
    class ChangesHowJsonIsRead(Block block) : BlockBehavior(block) { public override void Initialize(JsonObject properties) => JsonConvert.DefaultSettings = null; }
    class WritesFile(Block block) : BlockBehavior(block) { public override void Initialize(JsonObject properties) => System.IO.File.WriteAllText("a", "b"); }

    [Theory]
    [InlineData(typeof(Counts))]
    [InlineData(typeof(DerivedFromCounts))]
    [InlineData(typeof(Caches))]
    [InlineData(typeof(ReadsCache))]
    [InlineData(typeof(ByRef))]
    [InlineData(typeof(Deep))]
    [InlineData(typeof(OverridesScale))]
    [InlineData(typeof(InLambda))]
    [InlineData(typeof(InIterator))]
    [InlineData(typeof(Raises))]
    [InlineData(typeof(Translates))]
    [InlineData(typeof(ReadsData))]
    [InlineData(typeof(ReadsNestedData))]
    [InlineData(typeof(ThroughInterface))]
    [InlineData(typeof(InStaticConstructor))]
    [InlineData(typeof(WritesFile))]
    [InlineData(typeof(AsksAnother))]
    [InlineData(typeof(AsksAnotherIndirectly))]
    [InlineData(typeof(AsksAnotherOrItself))]
    [InlineData(typeof(ChangesHowJsonIsRead))]
    public void A_class_that_could_touch_something_shared_is_not(Type type) => Assert.False(new SharedState(_ => false).Untouched(type));

    [Fact] public void One_failure_does_not_change_what_is_said_about_others()
    {
        var shared = new SharedState(_ => false);
        for (int i = 0; i < 2; i++)
        {
            Assert.False(shared.Untouched(typeof(OverridesScale)));
            Assert.True(shared.Untouched(typeof(Reads)));
            Assert.False(shared.Untouched(typeof(Deep)));
            Assert.True(shared.Untouched(typeof(CallsItself)));
        }
    }

    [Fact] public void Code_changed_by_another_mod_is_not_fine() =>
        Assert.False(new SharedState(m => m.Name == "Scale").Untouched(typeof(Reads)));

    /// <summary>A mod's block that reads a static field, in an assembly that may also have a method referring to something missing.</summary>
    static Type BlockIn(string name, bool broken, bool open = false)
    {
        var module = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(name), AssemblyBuilderAccess.Run).DefineDynamicModule(name);
        var holder = module.DefineType("Holder", open ? TypeAttributes.Public : TypeAttributes.NotPublic);
        var field = holder.DefineField("Number", typeof(int), FieldAttributes.Public | FieldAttributes.Static);
        var other = holder.DefineMethod("Other", MethodAttributes.Public | MethodAttributes.Static).GetILGenerator();
        if (broken)
        {
            other.Emit(OpCodes.Ldsfld, 0x04FFFFF0);
            other.Emit(OpCodes.Pop);
        }
        other.Emit(OpCodes.Ret);
        holder.CreateType();
        var block = module.DefineType("ModBlock", TypeAttributes.Public, typeof(Block));
        var create = block.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, []).GetILGenerator();
        create.Emit(OpCodes.Ldarg_0);
        create.Emit(OpCodes.Call, typeof(Block).GetConstructor([])!);
        create.Emit(OpCodes.Ldsfld, field);
        create.Emit(OpCodes.Pop);
        create.Emit(OpCodes.Ret);
        return block.CreateType();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_static_field_only_counts_as_never_written_if_all_code_can_be_read(bool broken) =>
        Assert.Equal(!broken, new SharedState(_ => false).Untouched(BlockIn("mod-" + broken, broken)));

    [Fact]
    public void A_static_field_that_other_mods_can_write_counts_as_written() =>
        Assert.False(new SharedState(_ => false).Untouched(BlockIn("mod-open", false, open: true)));
}
