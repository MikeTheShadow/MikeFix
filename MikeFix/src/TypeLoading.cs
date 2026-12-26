using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;
using Variant = Vintagestory.API.Datastructures.OrderedDictionary<string, string>;

namespace MikeFix;

/// <summary>
/// Loads block, item and entity types faster: their files are read and parsed on all cores, each variant is
/// built with <see cref="VariantJson"/>, and the variants of a large type are spread over several threads
/// (the game uses one thread per type, so everything waits for the largest ones).
/// </summary>
internal static class TypeLoadingPatch
{
    const int VariantsPerTask = 48;

    delegate List<ResolvedVariant> GatherVariants(ModRegistryObjectTypeLoader self, AssetLocation baseCode, RegistryObjectVariantGroup[] groups, AssetLocation location, AssetLocation[] allowed, AssetLocation[] skip);
    delegate RegistryObjectType CreateAndPopulate(RegistryObjectType self, ICoreServerAPI api, AssetLocation code, JObject json, JsonSerializer serializer, Variant variant);

    static readonly GatherVariants gatherVariants = AccessTools.MethodDelegate<GatherVariants>(AccessTools.Method(typeof(ModRegistryObjectTypeLoader), "GatherVariants"));
    static readonly CreateAndPopulate createAndPopulate = AccessTools.MethodDelegate<CreateAndPopulate>(AccessTools.Method(typeof(RegistryObjectType), "CreateAndPopulate"));

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(ModRegistryObjectTypeLoader), "GatherVariantsAndPopulate"),
            prefix: new HarmonyMethod(typeof(TypeLoadingPatch), nameof(GatherPrefix)));
        harmony.Patch(AccessTools.Method(typeof(ModRegistryObjectTypeLoader), "AssetsLoaded"),
            transpiler: new HarmonyMethod(typeof(ParallelJson), nameof(ParallelJson.Transpiler)));
    }

    /// <summary>Worked out once per loader. By the time types are read, all mods have added their classes and patches.</summary>
    static readonly ConditionalWeakTable<ModRegistryObjectTypeLoader, Lazy<SafeToCreate?>> safeFor = new();

    internal static SafeToCreate? SafeFor(ModRegistryObjectTypeLoader loader, ICoreServerAPI api) =>
        safeFor.GetValue(loader, _ => new(() => ObjectCreationPatch.ForServer(api))).Value;

    /// <summary>What <see cref="VariantJson"/> does in its own way.</summary>
    static readonly GameMethod code = new(nameof(MikeFixConfig.SpeedUpTypeLoading), 
    [
        AccessTools.Method(typeof(ModRegistryObjectTypeLoader), "GatherVariantsAndPopulate"),
        .. AccessTools.GetDeclaredMethods(typeof(RegistryObjectType)).Where(m => m.Name is "solveByType" or "CreateAndPopulate"),
        AccessTools.Method(typeof(RegistryObject), nameof(RegistryObject.FillPlaceHolder), [typeof(string), typeof(string), typeof(string)]),
    ]);

    static bool GatherPrefix(ModRegistryObjectTypeLoader __instance, RegistryObjectType baseType, List<RegistryObjectType> typesResolved, ICoreServerAPI ___api)
    {
        if (!MF.Config.SpeedUpTypeLoading || baseType.VariantGroups is not { Length: > 0 } || !code.IsUnchanged) return true;
        List<ResolvedVariant> variants;
        try
        {
            variants = gatherVariants(__instance, baseType.Code, baseType.VariantGroups, baseType.Code, baseType.AllowedVariants, baseType.SkipVariants);
        }
        catch (Exception)
        {
            return true; // the game runs into the same exception and reports it
        }
        if (variants.Count == 0) return true;

        var source = baseType.jsonObject;
        var types = new RegistryObjectType[variants.Count];
        var safe = SafeFor(__instance, ___api);
        void Build(int from, int to)
        {
            var serializer = JsonUtil.CreateSerializerForDomain(baseType.Code.Domain);
            for (int i = from; i < to; i++)
            {
                var variant = variants[i];
                JObject json;
                try { json = (JObject)VariantJson.Resolve(source, variant.Code.Path, variant.CodeParts); }
                catch (Exception) { json = (JObject)source.DeepClone(); } // as above
                types[i] = createAndPopulate(baseType, ___api, variant.Code, json, serializer, variant.CodeParts);
                if (safe != null) ObjectCreationPatch.Prepare(types[i], ___api, safe);
            }
        }

        int tasks = (variants.Count + VariantsPerTask - 1) / VariantsPerTask;
        try
        {
            if (tasks == 1) Build(0, variants.Count);
            else Threads.For(tasks, t => Build(t * VariantsPerTask, Math.Min(variants.Count, (t + 1) * VariantsPerTask)));
        }
        catch (Exception e)
        {
            // A type must never be missing because of us: its blocks would be gone from the world. Its JSON hasn't been changed.
            ___api?.Logger?.Warning("[MikeFix] {0} is loaded by the game alone, because making its variants failed: {1}", baseType.Code, e);
            return true;
        }
        typesResolved.AddRange(types);
        baseType.jsonObject = null;
        return false;
    }
}

/// <summary>Reads and parses many JSON files at once. Results, their order and error messages stay the game's.</summary>
internal static class ParallelJson
{
    static readonly MethodInfo getMany = typeof(IAssetManager).GetMethods()
        .Single(m => m.Name == nameof(IAssetManager.GetMany) && m.IsGenericMethodDefinition);

    /// <summary>Replaces Assets.GetMany&lt;T&gt;(logger, path) for the raw JSON types.</summary>
    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        int replaced = 0;
        foreach (var ins in instructions)
        {
            if (ins.operand is MethodInfo { IsGenericMethod: true } m && m.GetGenericMethodDefinition() == getMany && typeof(JToken).IsAssignableFrom(m.GetGenericArguments()[0]))
            {
                replaced++;
                yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(ParallelJson), nameof(GetMany)).MakeGenericMethod(m.GetGenericArguments()))
                    .WithLabels(ins.labels).WithBlocks(ins.blocks);
            }
            else yield return ins;
        }
        if (replaced == 0) throw new InvalidOperationException("no GetMany<JToken> call found");
    }

    public static Dictionary<AssetLocation, T> GetMany<T>(IAssetManager assets, ILogger logger, string path, string domain)
    {
        if (!MF.Config.SpeedUpTypeLoading) return assets.GetMany<T>(logger, path, domain);
        var files = assets.GetMany(path, domain, loadAsset: false);
        var parsed = new T?[files.Count];
        var errors = new JsonReaderException?[files.Count];
        Threads.For(files.Count, i =>
        {
            var file = files[i];
            if (!file.IsLoaded()) file.Origin.LoadAsset(file);
            try { parsed[i] = file.ToObject<T>(); }
            catch (JsonReaderException e) { errors[i] = e; }
        });
        var result = new Dictionary<AssetLocation, T>(files.Count);
        for (int i = 0; i < files.Count; i++)
        {
            if (errors[i] != null) logger.Error("Syntax error in json file '{0}': {1}", files[i], errors[i]!.Message);
            else result.Add(files[i].Location, parsed[i]!);
        }
        return result;
    }
}
