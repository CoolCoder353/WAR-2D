using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Config;
using NUnit.Framework;

/// <summary>
/// v0.21.3 final review I1: every field of the AI config classes (<c>Config.Ai*Config</c>) is read by game code outside
/// <c>Config/</c>, so a number the parser requires but nothing plays by can't ship again (two dozen did in v0.21.3).
/// The compiled IL of the game assemblies (<c>WAR2D</c>, <c>WAR2D.Ai</c>, <c>WAR2D.Editor</c>; never the tests) is
/// scanned for field loads, like <see cref="AiAssemblyTests"/> scans for references. Reads count when they are in a
/// method outside the <c>Config</c> namespace, or in a config class's own accessor (<c>GetStyle</c>,
/// <c>AmbitionLeanOf</c>, ...) that such a method calls. The parser's and loader's reads never count, and the
/// resolver's (<see cref="AiPolicy"/>, which copies the policy into each difficulty) count only when the difficulty
/// field of the same name is read. A copy (<c>Clone</c>) is not a read. A write alone (a compound assignment is a read)
/// doesn't count either.
/// </summary>
public class AiConfigReadersTests
{
    /// <summary>The assemblies whose code counts as a reader.</summary>
    private static readonly string[] GameAssemblies = { "WAR2D", "WAR2D.Ai", "WAR2D.Editor" };

    /// <summary>
    /// Fields that need no reader outside <c>Config/</c>, each with its reason. Keep this short: a field nothing plays by
    /// is removed from the class, the parser (refused as removed) and <c>GameConfig.xml</c> instead.
    /// </summary>
    private static readonly Dictionary<string, string> NoReaderNeeded = new Dictionary<string, string>
    {
    };

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null))
        .ToDictionary(o => o.Value);

    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    [Test]
    public void EveryAiConfigFieldHasAReaderOutsideConfig()
    {
        Type[] configs = typeof(AiConfig).Assembly.GetTypes().Where(IsAiConfig).ToArray();
        CollectionAssert.IsSubsetOf(new[] { typeof(AiStyleConfig), typeof(AiPolicyConfig), typeof(AiPlayConfig), typeof(AiCommanderConfig) }, configs);
        Assembly[] readers = AppDomain.CurrentDomain.GetAssemblies().Where(a => GameAssemblies.Contains(a.GetName().Name)).ToArray();
        Assert.That(readers.Select(a => a.GetName().Name), Does.Contain("WAR2D").And.Contain("WAR2D.Ai"));

        SortedSet<string> dead = Unread(configs, readers, typeof(AiPolicy), typeof(AiDifficultyConfig));
        foreach (string allowed in NoReaderNeeded.Keys)
            Assert.That(dead.Remove(allowed), Is.True, $"{allowed} is on the no-reader list but is read (or gone): take it off the list");
        CollectionAssert.IsEmpty(dead,
            "AI config fields nothing outside Config/ reads (remove each from its class, refuse it in ConfigParser as removed and delete it from GameConfig.xml):\n"
            + string.Join("\n", dead));
    }

    /// <summary>
    /// The same guard over the rest of <c>GameConfig.xml</c>'s classes (<see cref="GameConfigData"/> and every other
    /// top-level <c>Config.*Config</c> class): a value the parser requires but nothing plays by is removed instead.
    /// </summary>
    [Test]
    public void EveryOtherConfigFieldHasAReaderOutsideConfig()
    {
        Type[] configs = typeof(GameConfigData).Assembly.GetTypes().Where(IsOtherConfig).ToArray();
        CollectionAssert.IsSubsetOf(new[] { typeof(GameConfigData), typeof(MapConfig), typeof(UnitConfig), typeof(EffectsConfig) }, configs);
        Assembly[] readers = AppDomain.CurrentDomain.GetAssemblies().Where(a => GameAssemblies.Contains(a.GetName().Name)).ToArray();

        SortedSet<string> dead = Unread(configs, readers, typeof(AiPolicy), typeof(AiDifficultyConfig));
        CollectionAssert.IsEmpty(dead,
            "Config fields nothing outside Config/ reads (remove each from its class, refuse it in ConfigParser and delete it from GameConfig.xml):\n"
            + string.Join("\n", dead));
    }

    [Test]
    public void TheScanSeesAReadAndCatchesAFieldOnlyTheParserReads()
    {
        // Positive controls in the game: a number the army plays by is read.
        Assembly[] readers = AppDomain.CurrentDomain.GetAssemblies().Where(a => GameAssemblies.Contains(a.GetName().Name)).ToArray();
        SortedSet<string> dead = Unread(new[] { typeof(AiPolicyConfig), typeof(AiStyleConfig) }, readers, typeof(AiPolicy), typeof(AiDifficultyConfig));
        Assert.That(dead, Does.Not.Contain("AiPolicyConfig.AttackAdvantage"));
        Assert.That(dead, Does.Not.Contain("AiStyleConfig.AmbitionLean"), "read through AmbitionLeanOf");

        // A probe config in this assembly: Read is read outside Config; Parsed only by a Config-namespace parser; Copied
        // only by the resolver into a target field nobody reads; Resolved by the resolver into one somebody does.
        Assembly tests = typeof(AiConfigReadersTests).Assembly;
        SortedSet<string> probe = Unread(new[] { typeof(AiGuardProbeConfig) }, new[] { tests }, typeof(AiGuardProbeResolver), typeof(AiGuardProbeTarget));
        CollectionAssert.AreEquivalent(new[] { "AiGuardProbeConfig.Parsed", "AiGuardProbeConfig.Copied", "AiGuardProbeConfig.Written" }, probe);
        Assert.That(AiGuardProbeReader.Use(new AiGuardProbeConfig()), Is.EqualTo(0f));
    }

    private static bool IsAiConfig(Type t) =>
        t.IsClass && t.Namespace == "Config" && t.DeclaringType == null && t.Name.StartsWith("Ai", StringComparison.Ordinal) && t.Name.EndsWith("Config", StringComparison.Ordinal);

    /// <summary>A top-level config class of <c>GameConfig.xml</c> outside the AI's (those are <see cref="IsAiConfig"/>).</summary>
    private static bool IsOtherConfig(Type t) =>
        t.IsClass && t.Namespace == "Config" && t.DeclaringType == null && !t.Name.StartsWith("Ai", StringComparison.Ordinal)
        && (t.Name == nameof(GameConfigData) || t.Name.EndsWith("Config", StringComparison.Ordinal));

    /// <summary>The outermost declaring type's namespace is <c>Config</c> (closures and iterators are nested types).</summary>
    private static bool InConfig(Type t)
    {
        while (t != null && t.DeclaringType != null) t = t.DeclaringType;
        return t != null && t.Namespace == "Config";
    }

    /// <summary>
    /// "Class.Field" for each public instance field of <paramref name="configs"/> that no method of <paramref name="readers"/>
    /// reads, by the rules in the class summary. <paramref name="resolver"/> copies fields into same-named fields of
    /// <paramref name="target"/>.
    /// </summary>
    private static SortedSet<string> Unread(Type[] configs, Assembly[] readers, Type resolver, Type target)
    {
        var configSet = new HashSet<Type>(configs);
        configSet.Add(target);
        var outside = new HashSet<FieldInfo>();
        var byResolver = new HashSet<FieldInfo>();
        var accessors = new Queue<MethodBase>();
        var seen = new HashSet<MethodBase>();

        foreach (Assembly assembly in readers)
            foreach (Type type in Types(assembly))
                foreach (MethodBase method in type.GetMethods(Declared).Cast<MethodBase>().Concat(type.GetConstructors(Declared)))
                {
                    bool isResolver = Outer(type) == resolver;
                    if (InConfig(type) && !isResolver) continue; // the parser, the loader, the config classes themselves
                    foreach (MemberInfo m in Reads(method))
                    {
                        if (m is FieldInfo f && configSet.Contains(f.DeclaringType)) (isResolver ? byResolver : outside).Add(f);
                        else if (!isResolver && m is MethodBase called && configSet.Contains(called.DeclaringType) && called.Name != "Clone" && seen.Add(called)) accessors.Enqueue(called);
                    }
                }
        // A config class's accessor called from outside reads for its caller (and so do the accessors it calls).
        while (accessors.Count > 0)
            foreach (MemberInfo m in Reads(accessors.Dequeue()))
            {
                if (m is FieldInfo f && configSet.Contains(f.DeclaringType)) outside.Add(f);
                else if (m is MethodBase called && configSet.Contains(called.DeclaringType) && called.Name != "Clone" && seen.Add(called)) accessors.Enqueue(called);
            }
        // The resolver's reads count when the target field of the same name is read.
        var targetRead = new HashSet<string>(outside.Where(f => f.DeclaringType == target).Select(f => f.Name));
        foreach (FieldInfo f in byResolver)
            if (f.DeclaringType != target && targetRead.Contains(f.Name)) outside.Add(f);

        var dead = new SortedSet<string>(StringComparer.Ordinal);
        foreach (Type config in configs)
            foreach (FieldInfo f in config.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                if (!outside.Contains(f)) dead.Add($"{config.Name}.{f.Name}");
        return dead;
    }

    private static Type Outer(Type t)
    {
        while (t.DeclaringType != null) t = t.DeclaringType;
        return t;
    }

    private static IEnumerable<Type> Types(Assembly assembly)
    {
        try { return assembly.GetTypes(); }
        catch (ReflectionTypeLoadException e) { return e.Types.Where(t => t != null); }
    }

    /// <summary>The fields a method body loads (ldfld, ldflda) and the methods it calls or takes the address of.</summary>
    private static IEnumerable<MemberInfo> Reads(MethodBase method)
    {
        MethodBody body;
        try { body = method.GetMethodBody(); }
        catch (Exception) { yield break; }
        if (body == null) yield break;
        byte[] il = body.GetILAsByteArray();
        int i = 0;
        while (i < il.Length)
        {
            short value = il[i++];
            if (value == 0xFE) value = unchecked((short)(0xFE00 | il[i++]));
            if (!OpCodesByValue.TryGetValue(value, out OpCode op)) throw new InvalidOperationException($"unknown opcode 0x{value:X} in {method.DeclaringType}.{method.Name}");
            switch (op.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar: i += 1; break;
                case OperandType.InlineVar: i += 2; break;
                case OperandType.InlineI8:
                case OperandType.InlineR: i += 8; break;
                case OperandType.InlineSwitch: i += 4 + 4 * BitConverter.ToInt32(il, i); break;
                case OperandType.InlineField:
                case OperandType.InlineMethod:
                {
                    int token = BitConverter.ToInt32(il, i);
                    i += 4;
                    bool load = op == OpCodes.Ldfld || op == OpCodes.Ldflda;
                    bool call = op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj || op == OpCodes.Ldftn || op == OpCodes.Ldvirtftn;
                    if (!load && !call) break;
                    MemberInfo member = Resolve(method, token);
                    if (member != null) yield return member;
                    break;
                }
                default: i += 4; break; // InlineI, InlineBrTarget, InlineSig, InlineString, InlineTok, InlineType, ShortInlineR
            }
        }
    }

    private static MemberInfo Resolve(MethodBase method, int token)
    {
        Type[] typeArgs = method.DeclaringType != null && method.DeclaringType.IsGenericType ? method.DeclaringType.GetGenericArguments() : null;
        Type[] methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
        try { return method.Module.ResolveMember(token, typeArgs, methodArgs); }
        catch (Exception) { return null; } // a member of an assembly that isn't loaded can't be a config field
    }
}

namespace Config
{
    /// <summary>The guard's probe (<see cref="AiConfigReadersTests"/>): only <see cref="Read"/> and <see cref="Resolved"/> are played by.</summary>
    public class AiGuardProbeConfig
    {
        public float Read, Parsed, Copied, Resolved, Written;
    }

    /// <summary>The probe's resolved form: <see cref="Resolved"/> is read outside Config, <see cref="Copied"/> isn't.</summary>
    public class AiGuardProbeTarget
    {
        public float Copied, Resolved;
    }

    /// <summary>The probe's parser: its reads never count.</summary>
    public static class AiGuardProbeParser
    {
        public static float Parse(AiGuardProbeConfig c) => c.Parsed + c.Read;
    }

    /// <summary>The probe's resolver: its reads count only when the same-named target field is read.</summary>
    public static class AiGuardProbeResolver
    {
        public static AiGuardProbeTarget Resolve(AiGuardProbeConfig c) => new AiGuardProbeTarget { Copied = c.Copied, Resolved = c.Resolved };
    }
}

/// <summary>The probe's game code: reads Read and the resolved Resolved, and only writes Written.</summary>
public static class AiGuardProbeReader
{
    public static float Use(Config.AiGuardProbeConfig c)
    {
        c.Written = 1f;
        return c.Read * Config.AiGuardProbeResolver.Resolve(c).Resolved;
    }
}
