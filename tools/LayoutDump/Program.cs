// LayoutDump: writes the Unity 2019.4 serialized field layout of every script class (MonoBehaviour / ScriptableObject)
// found in a game's Managed folder, as JSON for tools/convert_bz_bundles.py.
//
// usage: dotnet run -c Release --project tools/LayoutDump -- "<game>/<Game>_Data/Managed" out.json
//
// Metadata only (Mono.Cecil); no game code is loaded or executed, nothing from the games is copied anywhere except the
// derived layout description in out.json (keep it under reports/, which is git-ignored).
//
// Rules applied (Unity 2019.4, binary serialization without type trees):
//  * a field is serialized when it is an instance field, not const/readonly/[NonSerialized], and public or
//    [SerializeField]; [SerializeReference] fields are reported with kind "managedref" (layout unknown, unused here)
//  * serializable field types: bool, (s)byte, (u)short, (u)int, (u)long, float, double, char, string; enums; any
//    UnityEngine.Object subclass (PPtr); Unity built-in structs/classes (fixed layouts, handled by the reader);
//    [Serializable] non-abstract non-generic custom classes and structs (inline); T[] and List<T> of those (no nesting)
//  * generic custom field types are NOT serialized in 2019.4 (List<T> and ExposedReference<T> excepted); base classes
//    that are generic instances are walked with their type arguments substituted
//  * base class fields come first (walk from the UnityEngine.MonoBehaviour / ScriptableObject boundary down)
// Simple constructor defaults (ldarg.0; <constant>; stfld) are recorded as "def" so the converter can use them.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static class Program
{
    static readonly HashSet<string> Builtins = new HashSet<string>
    {
        "UnityEngine.Vector2", "UnityEngine.Vector3", "UnityEngine.Vector4", "UnityEngine.Vector2Int",
        "UnityEngine.Vector3Int", "UnityEngine.Quaternion", "UnityEngine.Color", "UnityEngine.Color32",
        "UnityEngine.Rect", "UnityEngine.RectInt", "UnityEngine.Bounds", "UnityEngine.BoundsInt",
        "UnityEngine.Matrix4x4", "UnityEngine.LayerMask", "UnityEngine.AnimationCurve", "UnityEngine.Gradient",
        "UnityEngine.RectOffset", "UnityEngine.GUIStyle", "UnityEngine.Hash128", "UnityEngine.ExposedReference`1",
        "UnityEngine.PropertyName", "UnityEngine.Rendering.SphericalHarmonicsL2",
    };

    static readonly Dictionary<string, string> Prims = new Dictionary<string, string>
    {
        ["System.Boolean"] = "bool", ["System.SByte"] = "i8", ["System.Byte"] = "u8", ["System.Int16"] = "i16",
        ["System.UInt16"] = "u16", ["System.Int32"] = "i32", ["System.UInt32"] = "u32", ["System.Int64"] = "i64",
        ["System.UInt64"] = "u64", ["System.Single"] = "f32", ["System.Double"] = "f64", ["System.Char"] = "char",
        ["System.String"] = "string",
    };

    static readonly Dictionary<string, AssemblyDefinition> Asms = new Dictionary<string, AssemblyDefinition>();
    static readonly JsonObject Types = new JsonObject();
    static readonly JsonObject Enums = new JsonObject();
    static readonly Queue<TypeDefinition> Pending = new Queue<TypeDefinition>();
    static readonly HashSet<string> Queued = new HashSet<string>();
    static readonly SortedDictionary<string, int> Unresolved = new SortedDictionary<string, int>();

    static int Main(string[] args)
    {
        if (args.Length != 2) { Console.Error.WriteLine("usage: LayoutDump <Managed dir> <out.json>"); return 2; }
        var managed = args[0];
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(managed);
        var rp = new ReaderParameters { AssemblyResolver = resolver, ReadingMode = ReadingMode.Deferred };
        foreach (var f in Directory.GetFiles(managed, "*.dll").OrderBy(x => x, StringComparer.Ordinal))
        {
            var n = Path.GetFileName(f);
            if (Excluded(Path.GetFileNameWithoutExtension(n))) continue;
            try { Asms[n] = AssemblyDefinition.ReadAssembly(f, rp); }
            catch (Exception e) { Console.Error.WriteLine($"skip {n}: {e.Message}"); }
        }

        var classes = new JsonObject();
        int count = 0;
        foreach (var kv in Asms)
        {
            foreach (var td in kv.Value.MainModule.GetTypes())
            {
                if (td.HasGenericParameters || td.IsInterface) continue;
                var kind = ScriptKind(td);
                if (kind == null) continue;
                var fields = new JsonArray();
                Flatten(td, fields, isScript: true);
                classes[kv.Key + "|" + ClassName(td)] = new JsonObject
                {
                    ["kind"] = kind, ["abstract"] = td.IsAbstract, ["fields"] = fields,
                    ["base"] = BaseKey(td),
                };
                count++;
            }
        }
        while (Pending.Count > 0)
        {
            var td = Pending.Dequeue();
            var fields = new JsonArray();
            Flatten(td, fields, isScript: false);
            Types[TypeKey(td)] = new JsonObject { ["struct"] = td.IsValueType, ["fields"] = fields };
        }
        var root = new JsonObject
        {
            ["managed"] = Path.GetFullPath(managed),
            ["classes"] = classes, ["types"] = Types, ["enums"] = Enums,
            ["unresolved"] = JsonSerializer.SerializeToNode(Unresolved),
        };
        var outDir = Path.GetDirectoryName(Path.GetFullPath(args[1]));
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
        File.WriteAllText(args[1], root.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
        Console.WriteLine($"{count} script classes, {Types.Count} serializable types, {Enums.Count} enums, " +
                          $"{Unresolved.Count} unresolved type refs -> {args[1]}");
        return 0;
    }

    static bool Excluded(string asm) =>
        asm == "mscorlib" || asm == "netstandard" || asm == "System" || asm.StartsWith("System.") ||
        asm.StartsWith("Mono.") || asm.StartsWith("Microsoft.") || asm == "Accessibility" ||
        asm.StartsWith("Unity.Burst.Cecil") || asm.StartsWith("Novell.");

    static string ClassName(TypeDefinition td) => td.FullName; // nested: Outer/Inner

    static string TypeKey(TypeDefinition td) => td.Module.Assembly.Name.Name + ".dll|" + td.FullName;

    // 'Asm.dll|Ns.Base' of the base class (generic instance -> its definition), null at the Unity base classes.
    static string BaseKey(TypeDefinition td)
    {
        if (td.BaseType == null) return null;
        var b = SafeResolve(td.BaseType);
        if (b == null) return null;
        var n = b.FullName;
        if (n == "UnityEngine.MonoBehaviour" || n == "UnityEngine.ScriptableObject") return null;
        return b.Module.Assembly.Name.Name + ".dll|" + n;
    }

    static string ScriptKind(TypeDefinition td)
    {
        for (TypeReference t = td.BaseType; t != null;)
        {
            var name = t is GenericInstanceType g ? g.ElementType.FullName : t.FullName;
            if (name == "UnityEngine.MonoBehaviour") return "MonoBehaviour";
            if (name == "UnityEngine.ScriptableObject") return "ScriptableObject";
            if (name == "UnityEngine.Object" || name == "System.Object") return null;
            var r = SafeResolve(t);
            if (r == null) return null;
            t = r.BaseType;
        }
        return null;
    }

    static bool IsUnityObject(TypeDefinition td)
    {
        for (TypeDefinition t = td; t != null;)
        {
            if (t.FullName == "UnityEngine.Object") return true;
            if (t.BaseType == null) return false;
            t = SafeResolve(t.BaseType);
        }
        return false;
    }

    static TypeDefinition SafeResolve(TypeReference t)
    {
        try
        {
            var r = t.Resolve();
            if (r == null) Unresolved[t.FullName] = Unresolved.TryGetValue(t.FullName, out var c) ? c + 1 : 1;
            return r;
        }
        catch
        {
            Unresolved[t.FullName] = Unresolved.TryGetValue(t.FullName, out var c) ? c + 1 : 1;
            return null;
        }
    }

    // Fields of td in serialization order: base classes first. isScript stops at the Unity base classes.
    static void Flatten(TypeDefinition top, JsonArray outFields, bool isScript)
    {
        var chain = new List<(TypeDefinition td, Dictionary<string, TypeReference> map)>();
        var map = new Dictionary<string, TypeReference>();
        TypeDefinition cur = top;
        while (cur != null)
        {
            var fn = cur.FullName;
            if (fn == "UnityEngine.MonoBehaviour" || fn == "UnityEngine.ScriptableObject" || fn == "UnityEngine.Object" ||
                fn == "System.Object" || fn == "System.ValueType") break;
            chain.Add((cur, map));
            var bt = cur.BaseType;
            if (bt == null) break;
            var next = SafeResolve(bt);
            if (next == null) break;
            var nmap = new Dictionary<string, TypeReference>();
            if (bt is GenericInstanceType git)
                for (int i = 0; i < git.GenericArguments.Count && i < next.GenericParameters.Count; i++)
                    nmap[next.GenericParameters[i].Name] = Subst(git.GenericArguments[i], map);
            map = nmap;
            cur = next;
        }
        chain.Reverse();
        foreach (var (td, m) in chain)
        {
            var defs = CtorDefaults(td);
            foreach (var f in td.Fields)
            {
                if (f.IsStatic || f.IsLiteral || f.IsInitOnly || f.IsNotSerialized) continue;
                bool sf = Has(f, "UnityEngine.SerializeField");
                bool sr = Has(f, "UnityEngine.SerializeReference");
                if (!f.IsPublic && !sf && !sr) continue;
                JsonNode desc = sr ? new JsonObject { ["k"] = "managedref" } : Describe(Subst(f.FieldType, m));
                if (desc == null) continue;
                var o = new JsonObject { ["n"] = f.Name, ["t"] = desc };
                var former = f.CustomAttributes
                    .Where(a => a.AttributeType.FullName == "UnityEngine.Serialization.FormerlySerializedAsAttribute")
                    .Select(a => a.ConstructorArguments.Count > 0 ? a.ConstructorArguments[0].Value as string : null)
                    .Where(s => s != null).ToList();
                if (former.Count > 0) o["fsa"] = new JsonArray(former.Select(s => (JsonNode)s).ToArray());
                if (defs.TryGetValue(f.Name, out var dv)) o["def"] = dv;
                if (td != top) o["decl"] = td.FullName;
                outFields.Add(o);
            }
        }
    }

    static bool Has(ICustomAttributeProvider p, string attr) => p.CustomAttributes.Any(a => a.AttributeType.FullName == attr);

    static TypeReference Subst(TypeReference t, Dictionary<string, TypeReference> map)
    {
        if (t is GenericParameter gp) return map.TryGetValue(gp.Name, out var r) ? r : t;
        if (t is ArrayType at) { var e = Subst(at.ElementType, map); return e == at.ElementType ? t : new ArrayType(e, at.Rank); }
        if (t is GenericInstanceType g)
        {
            var ng = new GenericInstanceType(g.ElementType);
            foreach (var a in g.GenericArguments) ng.GenericArguments.Add(Subst(a, map));
            return ng;
        }
        return t;
    }

    static JsonNode Describe(TypeReference t, bool inArray = false)
    {
        if (t is GenericParameter) return null;
        if (t.IsByReference || t.IsPointer) return null;
        if (t is ArrayType at)
        {
            if (inArray || at.Rank != 1) return null;
            var e = Describe(at.ElementType, true);
            return e == null ? null : new JsonObject { ["k"] = "array", ["e"] = e };
        }
        if (t is GenericInstanceType g)
        {
            var en = g.ElementType.FullName;
            if (en == "System.Collections.Generic.List`1")
            {
                if (inArray) return null;
                var e = Describe(g.GenericArguments[0], true);
                return e == null ? null : new JsonObject { ["k"] = "array", ["e"] = e, ["list"] = true };
            }
            if (en == "UnityEngine.ExposedReference`1") return new JsonObject { ["k"] = "builtin", ["t"] = "ExposedReference" };
            var gd = SafeResolve(g.ElementType);
            if (gd != null && IsUnityObject(gd)) return new JsonObject { ["k"] = "pptr", ["t"] = g.FullName };
            return null; // generic custom types are not serialized in 2019.4
        }
        if (Prims.TryGetValue(t.FullName, out var p)) return p;
        if (t.FullName.StartsWith("System.") && !t.FullName.Contains("/")) return null;
        var td = SafeResolve(t);
        if (td == null) return null;
        if (Builtins.Contains(td.FullName))
            return new JsonObject { ["k"] = "builtin", ["t"] = td.FullName.Substring(td.FullName.LastIndexOf('.') + 1) };
        if (td.IsEnum)
        {
            var u = td.Fields.First(f => !f.IsStatic).FieldType.FullName;
            var key = TypeKey(td);
            if (!Enums.ContainsKey(key))
            {
                var vals = new JsonObject();
                foreach (var f in td.Fields.Where(f => f.IsStatic && f.HasConstant))
                    vals[f.Name] = Convert.ToInt64(f.Constant);
                Enums[key] = new JsonObject { ["u"] = Prims[u], ["flags"] = Has(td, "System.FlagsAttribute"), ["v"] = vals };
            }
            return new JsonObject { ["k"] = "enum", ["t"] = key, ["u"] = Prims[u] };
        }
        if (IsUnityObject(td)) return new JsonObject { ["k"] = "pptr", ["t"] = td.FullName };
        if (td.IsInterface || td.HasGenericParameters) return null;
        if (Excluded(td.Module.Assembly.Name.Name)) return null;
        if (!td.IsSerializable) return null;
        if (!td.IsValueType && td.IsAbstract) return null;
        if (td.BaseType != null && (td.BaseType.FullName == "System.MulticastDelegate" || td.BaseType.FullName == "System.Delegate"))
            return null;
        var k = TypeKey(td);
        if (Queued.Add(k)) Pending.Enqueue(td);
        return new JsonObject { ["k"] = "class", ["t"] = k };
    }

    // Constant field initializers from the parameterless constructor: ldarg.0; <const...>; [newobj builtin ctor]; stfld.
    static Dictionary<string, JsonNode> CtorDefaults(TypeDefinition td)
    {
        var res = new Dictionary<string, JsonNode>();
        MethodDefinition ctor = null;
        try { ctor = td.Methods.FirstOrDefault(m => m.IsConstructor && !m.IsStatic && !m.HasParameters && m.HasBody); }
        catch { }
        if (ctor == null) return res;
        Mono.Collections.Generic.Collection<Instruction> ins;
        try { ins = ctor.Body.Instructions; } catch { return res; }
        for (int i = 0; i < ins.Count; i++)
        {
            if (ins[i].OpCode.Code != Code.Ldarg_0) continue;
            var consts = new List<JsonNode>();
            int j = i + 1;
            for (; j < ins.Count; j++)
            {
                var c = Const(ins[j]);
                if (c == null) break;
                consts.Add(c);
            }
            if (j >= ins.Count || consts.Count == 0) continue;
            JsonNode value = null;
            if (ins[j].OpCode.Code == Code.Newobj && ins[j].Operand is MethodReference mr && consts.Count == mr.Parameters.Count)
            {
                var dn = mr.DeclaringType.FullName;
                if (dn == "UnityEngine.Vector2" || dn == "UnityEngine.Vector3" || dn == "UnityEngine.Vector4" ||
                    dn == "UnityEngine.Color" || dn == "UnityEngine.Quaternion" || dn == "UnityEngine.Color32")
                {
                    value = new JsonArray(consts.ToArray());
                    j++;
                }
            }
            else if (consts.Count == 1) value = consts[0];
            if (value == null || j >= ins.Count) continue;
            if (ins[j].OpCode.Code == Code.Stfld && ins[j].Operand is FieldReference fr &&
                fr.DeclaringType.Resolve() == td && !res.ContainsKey(fr.Name))
                res[fr.Name] = value;
        }
        return res;
    }

    static JsonNode Const(Instruction x)
    {
        switch (x.OpCode.Code)
        {
            case Code.Ldc_I4_M1: return -1;
            case Code.Ldc_I4_0: return 0;
            case Code.Ldc_I4_1: return 1;
            case Code.Ldc_I4_2: return 2;
            case Code.Ldc_I4_3: return 3;
            case Code.Ldc_I4_4: return 4;
            case Code.Ldc_I4_5: return 5;
            case Code.Ldc_I4_6: return 6;
            case Code.Ldc_I4_7: return 7;
            case Code.Ldc_I4_8: return 8;
            case Code.Ldc_I4_S: return (int)(sbyte)x.Operand;
            case Code.Ldc_I4: return (int)x.Operand;
            case Code.Ldc_I8: return (long)x.Operand;
            case Code.Ldc_R4: { var f = (float)x.Operand; return float.IsFinite(f) ? f : null; }
            case Code.Ldc_R8: { var d = (double)x.Operand; return double.IsFinite(d) ? d : null; }
            case Code.Ldstr: return (string)x.Operand;
            default: return null;
        }
    }
}
