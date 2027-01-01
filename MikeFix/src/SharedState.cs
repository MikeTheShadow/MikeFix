using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Newtonsoft.Json;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;

namespace MikeFix;

/// <summary>
/// Reads the compiled code of a block, item or behavior class and says whether creating one could touch anything
/// shared with other objects: static fields, or code that can't be followed from here. A new object only knows
/// itself and its block or item, so without static state several can be created at once. Whatever can't be
/// followed counts as shared.
/// </summary>
/// <param name="addsCode">Whether another mod has changed this method, so that its own code isn't all that runs.</param>
internal sealed class SharedState(System.Func<MethodBase, bool> addsCode)
{
    const int MaxDepth = 24;
    const BindingFlags declared = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    /// <summary>Only work on what they are given. The game itself uses them on several threads while loading.</summary>
    static readonly HashSet<Type> known = [typeof(JsonObject), typeof(AssetLocation)];
    static readonly HashSet<string> systemNamespaces = ["System", "System.Collections", "System.Collections.Generic", "System.Linq", "System.Text", "System.Text.RegularExpressions", "System.Globalization", "System.Runtime.CompilerServices"];
    static readonly HashSet<string> notSystemTypes = ["System.Activator", "System.AppDomain", "System.Console", "System.Delegate", "System.Environment", "System.GC", "System.Type"];

    /// <summary>Read-only game constants commonly read from mod constructors/Initialize.</summary>
    static readonly HashSet<Type> immutableStaticHolders =
        [typeof(BlockFacing), typeof(GameMath), typeof(TagSet), typeof(ModelTransformNoDefaults), typeof(SoundAttributes)];

    /// <summary>Static fields in an assembly that are written outside their own static constructor (cached process-wide).</summary>
    static readonly ConcurrentDictionary<Assembly, HashSet<FieldInfo>> writtenFields = new();
    /// <summary>Assemblies with a method that can't be read. It could write any field that it can reach.</summary>
    static readonly ConcurrentDictionary<Assembly, bool> unreadable = new();

    /// <summary>What decided the last "no".</summary>
    public string Why { get; private set; } = "";

    bool No(MemberInfo? what, string because)
    {
        Why = $"{what?.DeclaringType?.Name}.{what?.Name} {because}";
        return false;
    }

    readonly Dictionary<(MethodBase, Type?), bool> methods = [];
    readonly Dictionary<Type, bool> data = [];

    /// <summary>Whether creating an object of this class, and calling its Initialize, stays within the object.</summary>
    public bool Untouched(Type type)
    {
        lock (methods)
        {
            try
            {
                for (var t = type; t != null && t != typeof(object); t = t.BaseType)
                {
                    if (t.GetConstructors(declared & ~BindingFlags.Static).Any(c => !Method(c, type, 0))) return false;
                }
                return type.GetMethods(declared & ~BindingFlags.DeclaredOnly & ~BindingFlags.Static)
                    .Where(m => m.Name == nameof(CollectibleBehavior.Initialize)).All(m => Method(m, type, 0));
            }
            catch (Exception e) { return No(type, e.GetType().Name); } // refers to something that isn't there, for example another mod
        }
    }

    /// <param name="self">The class of the object being created, to know which override a call reaches.</param>
    bool Method(MethodBase method, Type? self, int depth)
    {
        if (methods.TryGetValue((method, self), out bool fine)) return fine;
        if (depth > MaxDepth || addsCode(method)) return methods[(method, self)] = No(method, "patched or too deep");
        if (OfGame(method)) return methods[(method, self)] = true;
        if (method.GetMethodBody() == null) return methods[(method, self)] = No(method, "has no code");
        methods[(method, self)] = true; // for code that calls itself; corrected below
        var code = PatchProcessor.ReadMethodBody(method).ToArray();
        fine = StaticConstructor(method.DeclaringType!, depth) && Enumerable.Range(0, code.Length).All(i => Instruction(code, i, method, self, depth + 1));
        if (!fine) Forget(); // others may have relied on the assumption above
        return methods[(method, self)] = fine;
    }

    void Forget()
    {
        methods.Clear();
        data.Clear();
    }

    /// <summary>The game's own classes don't touch anything shared here (checked by hand for 1.22.8 and 1.23.0-rc.1).</summary>
    static bool OfGame(MethodBase method) =>
        (method.IsConstructor && !method.IsStatic || method.Name == nameof(CollectibleBehavior.Initialize)) && SafeToCreate.Game.Contains(method.DeclaringType!.Assembly)
        && (typeof(RegistryObject).IsAssignableFrom(method.DeclaringType) || typeof(CollectibleBehavior).IsAssignableFrom(method.DeclaringType));

    bool StaticConstructor(Type type, int depth) => type.TypeInitializer is not { } init || type.Assembly == typeof(object).Assembly || Method(init, null, depth + 1);

    bool Instruction(KeyValuePair<OpCode, object>[] all, int at, MethodBase within, Type? self, int depth)
    {
        var (code, operand) = (all[at].Key, (object?)all[at].Value);
        if (code == OpCodes.Calli) return No(operand as MemberInfo, code.Name!);
        if (code == OpCodes.Ldsflda)
        {
            if (operand is FieldInfo { IsStatic: true, IsInitOnly: true } ro && immutableStaticHolders.Contains(ro.DeclaringType!)) return true;
            return No(operand as MemberInfo, code.Name!);
        }
        if (operand is FieldInfo { IsStatic: true } field)
        {
            if (code == OpCodes.Stsfld) return LambdaCache(field) || within is ConstructorInfo { IsStatic: true } && within.DeclaringType == field.DeclaringType || No(field, "is written");
            if (code != OpCodes.Ldsfld) return No(field, code.Name!);
            if (LambdaCache(field)) return true;
            if (immutableStaticHolders.Contains(field.DeclaringType!)) return true;
            if (field.DeclaringType == typeof(TreeAttribute) && field.Name == nameof(TreeAttribute.AttributeIdMapping)) return true;
            if (field.DeclaringType == typeof(RuntimeEnv) && field.Name == nameof(RuntimeEnv.DebugTextureDispose)) return true;
            if (NeverChanges(field.FieldType) && (field.IsInitOnly || field.IsLiteral || IsEffectivelyReadOnly(field)))
                return System(field.DeclaringType!) || StaticConstructor(field.DeclaringType!, depth);
            return No(field, "is read");
        }
        if (operand is not MethodBase called) return true;

        var owner = called.DeclaringType;
        if (owner == null) return false;
        if (owner == typeof(Type) && (called.Name == nameof(Type.GetTypeFromHandle) || called.Name == "get_TypeHandle")) return true;
        if (owner == typeof(GC) && called.Name is "AllocateNewArray" or nameof(GC.AllocateUninitializedArray)) return true;
        if (DeserializesGenericArgs(owner))
        {
            if (called.IsGenericMethod && !called.GetGenericArguments().All(t => Data(t, depth))) return No(called, $"({Why})");
            if (owner.IsGenericType && !owner.GetGenericArguments().All(t => Data(t, depth))) return No(called, $"({Why})");
        }
        if (System(owner) && called is MethodInfo { IsStatic: true, IsSpecialName: true } && called.Name.StartsWith("set_")) return No(called, "changes a setting");
        if (known.Contains(owner) || System(owner)) return !addsCode(called) || No(called, "patched");
        if (owner.BaseType == typeof(MulticastDelegate)) return called.IsConstructor || No(called, "calls a delegate"); // calling one could lead anywhere
        // Another object may have another class, even if both have the same base.
        if (self != null && !called.IsStatic && !(!within.IsStatic && OnItself(all, at, called))) self = null;
        if (called is MethodInfo { IsVirtual: true, IsFinal: false } m && !owner.IsSealed && code != OpCodes.Call)
        {
            // Only for the new object itself is it certain which override runs, so all others are left out.
            if (self == null || owner.IsInterface || !owner.IsAssignableFrom(self) || within.IsStatic) return No(called, "could be any override");
            var reached = self.GetMethods(declared & ~BindingFlags.DeclaredOnly).FirstOrDefault(o => o.GetBaseDefinition() == m.GetBaseDefinition());
            return reached != null && Method(reached, self, depth);
        }
        // System code can call any override of an object made here, for example to go through a list the mod writes itself.
        if (code == OpCodes.Newobj && !owner.GetMethods(declared & ~BindingFlags.Static).Where(o => o.IsVirtual).All(o => Method(o, owner, depth))) return false;
        return Method(called, self != null && owner.IsAssignableFrom(self) ? self : null, depth);
    }

    /// <summary>
    /// Whether a method is called on the object whose code this is: follows back what the call takes from the stack, to what was put there
    /// before its parameters. Says no if that depends on a condition.
    /// </summary>
    static bool OnItself(KeyValuePair<OpCode, object>[] all, int at, MethodBase called)
    {
        int above = all[at].Key == OpCodes.Ldftn ? 0 : called.GetParameters().Length;
        for (int i = at - 1; i >= 0; i--)
        {
            var (code, operand) = (all[i].Key, (object?)all[i].Value);
            if (code.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Return or FlowControl.Throw) return false;
            int puts = Puts(code, operand);
            if (above < puts) return code == OpCodes.Ldarg_0 && !JumpedInto(all, i, at);
            above += Takes(code, operand) - puts;
        }
        return false;
    }

    /// <summary>Whether some jump lands after the first and up to the second instruction, with another object on the stack, as in (other ?? this).Do().</summary>
    static bool JumpedInto(KeyValuePair<OpCode, object>[] all, int after, int upTo)
    {
        int from = 0, to = 0;
        for (int i = 0; i < upTo; i++)
        {
            int size = Size(all[i].Key, all[i].Value);
            if (i < after) from += size;
            to += size;
        }
        return all.Where(i => i.Key.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch)
            .SelectMany(i => i.Value is Array many ? many.Cast<object?>() : [i.Value])
            .Any(target => KnownCode.Offset(target) is not int offset || offset > from && offset <= to);
    }

    static int Size(OpCode code, object? operand) => code.Size + code.OperandType switch
    {
        OperandType.InlineNone => 0,
        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
        OperandType.InlineVar => 2,
        OperandType.InlineI8 or OperandType.InlineR => 8,
        OperandType.InlineSwitch => 4 + 4 * ((Array)operand!).Length,
        _ => 4,
    };

    static int Puts(OpCode code, object? operand) => code.StackBehaviourPush switch
    {
        StackBehaviour.Push0 => 0,
        StackBehaviour.Push1_push1 => 2,
        StackBehaviour.Varpush => operand is MethodInfo m && m.ReturnType == typeof(void) || operand is ConstructorInfo ? 0 : 1,
        _ => 1,
    };

    static int Takes(OpCode code, object? operand) => code.StackBehaviourPop switch
    {
        StackBehaviour.Pop0 => 0,
        StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
        StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi or StackBehaviour.Popi_popi8 or StackBehaviour.Popi_popr4
            or StackBehaviour.Popi_popr8 or StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi => 2,
        StackBehaviour.Varpop when operand is MethodBase m => m.GetParameters().Length + (m.IsStatic || code == OpCodes.Newobj ? 0 : 1),
        _ => 3,
    };

    /// <summary>Only JSON deserialization constructs arbitrary generic argument types via reflection.</summary>
    static bool DeserializesGenericArgs(Type owner) =>
        owner == typeof(JsonObject) || owner.Assembly == typeof(JsonConvert).Assembly;

    /// <summary>Another mod may write it as well.</summary>
    static bool OpenToOthers(FieldInfo field) => (field.IsPublic || field.IsFamily || field.IsFamilyOrAssembly) && field.DeclaringType!.IsVisible;

    /// <summary>True if a static primitive/string field is never written outside its own static constructor.</summary>
    bool IsEffectivelyReadOnly(FieldInfo field)
    {
        var asm = field.DeclaringType?.Assembly;
        if (asm == null || asm == typeof(object).Assembly) return false;
        var written = writtenFields.GetOrAdd(asm, static a =>
        {
            var set = new HashSet<FieldInfo>();
            Type[] types;
            try { types = a.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray()!; }
            foreach (var type in types)
            {
                foreach (var m in type.GetMembers(declared).OfType<MethodBase>())
                {
                    try
                    {
                        if (m.GetMethodBody() == null) continue;
                        foreach (var ins in PatchProcessor.ReadMethodBody(m))
                        {
                            if ((ins.Key == OpCodes.Stsfld || ins.Key == OpCodes.Ldsflda) && ins.Value is FieldInfo f)
                            {
                                if (!(m is ConstructorInfo { IsStatic: true } && m.DeclaringType == f.DeclaringType))
                                    set.Add(f);
                            }
                        }
                    }
                    catch (Exception) { unreadable[a] = true; }
                }
            }
            return set;
        });
        return !written.Contains(field) && (field.IsInitOnly || !OpenToOthers(field) && !unreadable.ContainsKey(asm));
    }

    /// <summary>The compiler keeps lambdas in static fields. Filling one twice does no harm.</summary>
    static bool LambdaCache(FieldInfo field) => field.Name.StartsWith("<>9") && field.DeclaringType!.IsDefined(typeof(CompilerGeneratedAttribute), false);

    static bool NeverChanges(Type type) => type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal);

    static bool System(Type type)
    {
        while (type.DeclaringType != null) type = type.DeclaringType;
        if (type.Assembly == typeof(JsonConvert).Assembly) return true;
        return type.Namespace is { } space && systemNamespaces.Contains(space) && type.Assembly.GetName().Name!.StartsWith("System.") && !notSystemTypes.Contains(type.FullName!);
    }

    /// <summary>JSON is read into such types through their constructors and setters.</summary>
    bool Data(Type type, int depth)
    {
        if (type.HasElementType) return Data(type.GetElementType()!, depth);
        if (type.IsGenericParameter) return No(type, "is a type parameter");
        if (type.IsGenericType && !type.GetGenericArguments().All(t => Data(t, depth))) return false;
        if (type.IsEnum || type.IsPrimitive || System(type) || known.Contains(type)) return true;
        if (data.TryGetValue(type, out bool fine)) return fine;
        if (depth > MaxDepth) return No(type, "too deep");
        data[type] = true;
        fine = (!type.IsInterface && !type.IsAbstract || No(type, "is abstract"))
            && type.GetConstructors(declared & ~BindingFlags.Static).All(c => Method(c, type, depth + 1))
            && (type.BaseType == null || type.BaseType == typeof(object) || type.BaseType == typeof(ValueType) || Data(type.BaseType, depth + 1))
            && type.GetProperties(declared).All(p => p.SetMethod == null || Method(p.SetMethod, type, depth + 1))
            && type.GetFields(declared & ~BindingFlags.Static).All(f => Data(f.FieldType, depth + 1))
            && !type.GetMethods(declared).Any(m => m.IsDefined(typeof(System.Runtime.Serialization.OnDeserializedAttribute), false))
            && !type.IsDefined(typeof(JsonConverterAttribute), false);
        if (!fine) Forget();
        return data[type] = fine;
    }
}
