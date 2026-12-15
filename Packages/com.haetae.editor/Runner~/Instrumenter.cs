using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Haetae.Runner
{
    /// <summary>
    /// Rewrites the IL of package code: dangerous calls, Unity calls and native (P/Invoke) calls are redirected to stubs that go through Probe.
    /// Original branch targets stay intact because each instruction is modified in place, and anything new is inserted only after it.
    /// </summary>
    sealed class Instrumenter
    {
        readonly IAssemblyResolver resolver;
        readonly HashSet<string> packageAssemblies;
        public int Rewritten, Skipped;

        public Instrumenter(IAssemblyResolver resolver, HashSet<string> packageAssemblies)
        {
            this.resolver = resolver;
            this.packageAssemblies = packageAssemblies;
        }

        public byte[] Rewrite(byte[] input)
        {
            var asm = AssemblyDefinition.ReadAssembly(new MemoryStream(input), new ReaderParameters { AssemblyResolver = resolver, ReadingMode = ReadingMode.Immediate });
            foreach (var module in asm.Modules) new ModuleRewriter(this, module).Run();
            asm.Name.HasPublicKey = false;
            asm.Name.PublicKey = new byte[0];
            foreach (var m in asm.Modules) m.Attributes &= ~ModuleAttributes.StrongNameSigned;
            var ms = new MemoryStream();
            asm.Write(ms);
            return ms.ToArray();
        }

        public static string AssemblyOf(TypeReference t)
        {
            var s = t.Scope;
            if (s is AssemblyNameReference an) return an.Name;
            if (s is ModuleDefinition md) return md.Assembly.Name.Name;
            if (s is ModuleReference mr) return mr.Name;
            return "";
        }

        static bool IsFramework(string asm)
        {
            return asm == "mscorlib" || asm == "netstandard" || asm == "System" || asm.StartsWith("System.") || asm.StartsWith("Microsoft.");
        }

        static bool IsUnity(string asm)
        {
            return asm.StartsWith("UnityEngine") || asm.StartsWith("UnityEditor") || asm.StartsWith("Unity.");
        }

        sealed class ModuleRewriter
        {
            readonly Instrumenter owner;
            readonly ModuleDefinition module;
            readonly TypeDefinition stubs;
            readonly MethodReference hit, getStatic, setStatic, loadBytes, invoke, fieldGet, fieldSet;
            readonly Dictionary<string, MethodDefinition> cache = new Dictionary<string, MethodDefinition>();

            public ModuleRewriter(Instrumenter owner, ModuleDefinition module)
            {
                this.owner = owner;
                this.module = module;
                stubs = new TypeDefinition("", "<Haetae>Stubs", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed, module.TypeSystem.Object);
                hit = module.ImportReference(typeof(Probe).GetMethod("Hit"));
                getStatic = module.ImportReference(typeof(Probe).GetMethod("GetStatic"));
                setStatic = module.ImportReference(typeof(Probe).GetMethod("SetStatic"));
                loadBytes = module.ImportReference(typeof(Probe).GetMethod("LoadBytes"));
                invoke = module.ImportReference(typeof(Probe).GetMethod("Invoke"));
                fieldGet = module.ImportReference(typeof(Probe).GetMethod("FieldGet"));
                fieldSet = module.ImportReference(typeof(Probe).GetMethod("FieldSet"));
            }

            public void Run()
            {
                var types = new List<TypeDefinition>();
                Collect(module.Types, types);
                foreach (var t in types)
                    foreach (var m in t.Methods)
                        if (m.HasBody) RewriteBody(m);
                module.Types.Add(stubs);
            }

            static void Collect(IEnumerable<TypeDefinition> src, List<TypeDefinition> dst)
            {
                foreach (var t in src) { dst.Add(t); Collect(t.NestedTypes, dst); }
            }

            void RewriteBody(MethodDefinition method)
            {
                var body = method.Body;
                var il = body.GetILProcessor();
                var list = body.Instructions.ToList();
                foreach (var ins in list)
                {
                    try
                    {
                        if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Newobj) && ins.Operand is MethodReference mr)
                        {
                            if (ins.Previous != null && (ins.Previous.OpCode == OpCodes.Constrained || ins.Previous.OpCode == OpCodes.Tail)) continue;
                            var target = Redirect(mr, ins.OpCode == OpCodes.Newobj, ins.OpCode == OpCodes.Callvirt);
                            if (target == null) continue;
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = target;
                            owner.Rewritten++;
                        }
                        else if ((ins.OpCode == OpCodes.Ldsfld || ins.OpCode == OpCodes.Stsfld) && ins.Operand is FieldReference fr && IsUnity(AssemblyOf(fr.DeclaringType)))
                        {
                            if (fr.FieldType.ContainsGenericParameter || fr.DeclaringType.ContainsGenericParameter) continue;
                            var name = Name(fr.DeclaringType) + "::" + fr.Name;
                            var ftype = fr.FieldType;
                            if (ins.OpCode == OpCodes.Ldsfld)
                            {
                                ins.OpCode = OpCodes.Ldstr; ins.Operand = name;
                                var a = il.Create(OpCodes.Ldtoken, ftype);
                                var b = il.Create(OpCodes.Call, getStatic);
                                var c = IsValueType(ftype) ? il.Create(OpCodes.Unbox_Any, ftype) : il.Create(OpCodes.Castclass, ftype);
                                il.InsertAfter(ins, a); il.InsertAfter(a, b); il.InsertAfter(b, c);
                            }
                            else
                            {
                                if (IsValueType(ftype)) { ins.OpCode = OpCodes.Box; ins.Operand = ftype; }
                                else { ins.OpCode = OpCodes.Nop; ins.Operand = null; }
                                var a = il.Create(OpCodes.Ldstr, name);
                                var b = il.Create(OpCodes.Call, setStatic);
                                il.InsertAfter(ins, a); il.InsertAfter(a, b);
                            }
                            owner.Rewritten++;
                        }
                    }
                    catch (Exception)
                    {
                        owner.Skipped++;
                    }
                }
                body.MaxStackSize = Math.Max(body.MaxStackSize, 8);
            }

            static string Name(TypeReference t) { return t.FullName.Replace('/', '+'); }

            bool IsValueType(TypeReference t)
            {
                if (t.IsPrimitive || t.MetadataType == MetadataType.ValueType) return true;
                if (t is ByReferenceType || t is PointerType || t.IsArray || t.MetadataType == MetadataType.String || t.MetadataType == MetadataType.Object) return false;
                try { var d = t.Resolve(); if (d != null) return d.IsValueType; } catch { }
                return t.IsValueType;
            }

            /// <summary>Returns the method to call instead, or null to leave the call as is.</summary>
            MethodReference Redirect(MethodReference mr, bool isNewobj, bool wasVirtual)
            {
                // A closed generic Unity call such as AssetDatabase.LoadAssetAtPath<Texture2D>(path): stub it with the concrete types.
                // Left alone, it would call into the real Unity assembly and fail, because there is no Unity engine in the sandbox.
                if (mr is GenericInstanceMethod gim)
                {
                    var asm0 = AssemblyOf(mr.DeclaringType);
                    if (IsFramework(asm0) || owner.packageAssemblies.Contains(asm0)) return null;
                    var flat = Flatten(gim);
                    if (flat == null) return null;
                    var api0 = Name(flat.DeclaringType) + "::" + flat.Name;
                    return Stub(flat, api0, Policy.ForUnity(api0), isNewobj, wasVirtual);
                }
                if (mr.DeclaringType is GenericInstanceType || mr.DeclaringType.IsArray) return null;
                if (mr.ReturnType.ContainsGenericParameter) return null;
                foreach (var p in mr.Parameters) if (p.ParameterType.ContainsGenericParameter) return null;

                var asm = AssemblyOf(mr.DeclaringType);
                var api = Name(mr.DeclaringType) + "::" + mr.Name;
                var first = mr.Parameters.Count > 0 ? mr.Parameters[0].ParameterType.FullName : null;

                if (owner.packageAssemblies.Contains(asm))
                {
                    MethodDefinition md = null;
                    try { md = mr.Resolve(); } catch { }
                    if (md == null || !md.IsPInvokeImpl) return null;
                    var pi = md.PInvokeInfo;
                    return Stub(mr, "pinvoke:" + (pi != null && pi.Module != null ? pi.Module.Name : "?") + "!" + (pi != null && !string.IsNullOrEmpty(pi.EntryPoint) ? pi.EntryPoint : md.Name), Probe.Emulate, isNewobj, wasVirtual);
                }

                if (IsFramework(asm))
                {
                    if ((api == "System.Reflection.Assembly::Load" || api == "System.AppDomain::Load") && first == "System.Byte[]" && mr.Parameters.Count == 1)
                        return Special(mr, "load", isNewobj);
                    if ((api == "System.Reflection.MethodBase::Invoke" || api == "System.Reflection.MethodInfo::Invoke") && mr.Parameters.Count == 2)
                        return Special(mr, "invoke", isNewobj);
                    if (api == "System.Reflection.FieldInfo::GetValue" && mr.Parameters.Count == 1) return Special(mr, "fget", isNewobj);
                    if (api == "System.Reflection.FieldInfo::SetValue" && mr.Parameters.Count == 2) return Special(mr, "fset", isNewobj);
                    int mode;
                    if (!Policy.For(api, isNewobj, first, out mode)) return null;
                    return Stub(mr, api, mode, isNewobj, wasVirtual);
                }

                // Delegate creation/invocation and struct (Vector3 etc.) operations are left alone.
                TypeDefinition td = null;
                try { td = mr.DeclaringType.Resolve(); } catch { }
                if (td != null && (td.IsValueType || (td.BaseType != null && td.BaseType.FullName == "System.MulticastDelegate"))) return null;

                // Unity, VRChat SDK and other assemblies outside the package: their real code would try to call into the Unity native engine, so it is emulated.
                return Stub(mr, api, Policy.ForUnity(api), isNewobj, wasVirtual);
            }

            static MethodReference Flatten(GenericInstanceMethod g)
            {
                foreach (var a in g.GenericArguments) if (a.ContainsGenericParameter) return null;
                if (g.DeclaringType is GenericInstanceType || g.DeclaringType.IsArray) return null;
                Func<TypeReference, TypeReference> sub = null;
                sub = t =>
                {
                    var gp = t as GenericParameter;
                    if (gp != null) return gp.Type == GenericParameterType.Method && gp.Position < g.GenericArguments.Count ? g.GenericArguments[gp.Position] : null;
                    var at = t as ArrayType;
                    if (at != null && at.IsVector && at.ElementType is GenericParameter) { var e = sub(at.ElementType); return e == null ? null : new ArrayType(e); }
                    return t.ContainsGenericParameter ? null : t;
                };
                var m = g.ElementMethod;
                var ret = sub(m.ReturnType);
                if (ret == null) return null;
                var f = new MethodReference(m.Name, ret, m.DeclaringType) { HasThis = m.HasThis, ExplicitThis = m.ExplicitThis };
                foreach (var p in m.Parameters)
                {
                    var pt = sub(p.ParameterType);
                    if (pt == null) return null;
                    f.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, pt));
                }
                return f;
            }

            MethodReference Special(MethodReference mr, string kind, bool isNewobj)
            {
                var key = kind + "|" + mr.FullName;
                MethodDefinition s;
                if (cache.TryGetValue(key, out s)) return s;
                s = NewStub(mr, isNewobj, out int argCount);
                var il = s.Body.GetILProcessor();
                if (kind == "load")
                {
                    il.Emit(OpCodes.Ldarg, s.Parameters[argCount - 1]);
                    il.Emit(OpCodes.Call, loadBytes);
                }
                else if (kind == "fget")
                {
                    il.Emit(OpCodes.Ldarg, s.Parameters[0]);
                    il.Emit(OpCodes.Ldarg, s.Parameters[1]);
                    il.Emit(OpCodes.Call, fieldGet);
                }
                else if (kind == "fset")
                {
                    il.Emit(OpCodes.Ldarg, s.Parameters[0]);
                    il.Emit(OpCodes.Ldarg, s.Parameters[1]);
                    il.Emit(OpCodes.Ldarg, s.Parameters[2]);
                    il.Emit(OpCodes.Call, fieldSet);
                }
                else
                {
                    il.Emit(OpCodes.Ldarg, s.Parameters[0]);
                    il.Emit(OpCodes.Ldarg, s.Parameters[1]);
                    il.Emit(OpCodes.Ldarg, s.Parameters[2]);
                    il.Emit(OpCodes.Call, invoke);
                }
                il.Emit(OpCodes.Ret);
                cache[key] = s;
                stubs.Methods.Add(s);
                return s;
            }

            MethodDefinition NewStub(MethodReference mr, bool isNewobj, out int argCount)
            {
                var ret = isNewobj ? mr.DeclaringType : mr.ReturnType;
                var s = new MethodDefinition("s" + cache.Count, MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, module.ImportReference(ret));
                if (mr.HasThis && !isNewobj)
                {
                    TypeReference self = mr.DeclaringType;
                    if (IsValueType(self)) self = new ByReferenceType(self);
                    s.Parameters.Add(new ParameterDefinition("self", ParameterAttributes.None, module.ImportReference(self)));
                }
                foreach (var p in mr.Parameters)
                    s.Parameters.Add(new ParameterDefinition(p.Name, ParameterAttributes.None, module.ImportReference(p.ParameterType)));
                argCount = s.Parameters.Count;
                return s;
            }

            MethodReference Stub(MethodReference mr, string api, int mode, bool isNewobj, bool wasVirtual)
            {
                var key = mode + "|" + api + "|" + mr.FullName + "|" + isNewobj + "|" + wasVirtual;
                MethodDefinition s;
                if (cache.TryGetValue(key, out s)) return s;
                int n;
                s = NewStub(mr, isNewobj, out n);
                var il = s.Body.GetILProcessor();
                var arr = new VariableDefinition(module.ImportReference(typeof(object[])));
                s.Body.Variables.Add(arr);
                s.Body.InitLocals = true;

                // Gather the arguments into object[]. Byref and pointer arguments are left as null.
                il.Emit(OpCodes.Ldc_I4, n);
                il.Emit(OpCodes.Newarr, module.TypeSystem.Object);
                il.Emit(OpCodes.Stloc, arr);
                for (int i = 0; i < n; i++)
                {
                    var pt = s.Parameters[i].ParameterType;
                    if (mr.HasThis && !isNewobj && i == 0) continue; // the instance itself is not recorded
                    il.Emit(OpCodes.Ldloc, arr);
                    il.Emit(OpCodes.Ldc_I4, i);
                    if (pt is ByReferenceType || pt is PointerType || pt.IsPointer) il.Emit(OpCodes.Ldnull);
                    else
                    {
                        il.Emit(OpCodes.Ldarg, s.Parameters[i]);
                        if (IsValueType(pt)) il.Emit(OpCodes.Box, pt);
                    }
                    il.Emit(OpCodes.Stelem_Ref);
                }
                il.Emit(OpCodes.Ldstr, api);
                il.Emit(OpCodes.Ldc_I4, mode);
                il.Emit(OpCodes.Ldloc, arr);
                il.Emit(OpCodes.Call, hit);

                var ret = s.ReturnType;
                if (mode == Probe.Pass)
                {
                    il.Emit(OpCodes.Pop);
                    for (int i = 0; i < n; i++) il.Emit(OpCodes.Ldarg, s.Parameters[i]);
                    if (isNewobj) il.Emit(OpCodes.Newobj, mr);
                    else il.Emit(mr.HasThis && wasVirtual && !IsValueType(mr.DeclaringType) ? OpCodes.Callvirt : OpCodes.Call, mr);
                    il.Emit(OpCodes.Ret);
                }
                else if (ret.MetadataType == MetadataType.Void)
                {
                    il.Emit(OpCodes.Pop);
                    il.Emit(OpCodes.Ret);
                }
                else if (ret.MetadataType == MetadataType.String || (ret is ArrayType at && at.IsVector))
                {
                    // A faked string is "" and a faked array is empty, never null: real Unity APIs rarely return null here,
                    // and a NullReferenceException would end the run before the interesting part.
                    var done = il.Create(OpCodes.Ret);
                    il.Emit(OpCodes.Isinst, ret);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Brtrue, done);
                    il.Emit(OpCodes.Pop);
                    if (ret.MetadataType == MetadataType.String) il.Emit(OpCodes.Ldstr, "");
                    else { il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Newarr, ((ArrayType)ret).ElementType); }
                    il.Append(done);
                }
                else if (!IsValueType(ret) && !(ret is ByReferenceType) && !(ret is PointerType))
                {
                    il.Emit(OpCodes.Isinst, ret);
                    il.Emit(OpCodes.Ret);
                }
                else
                {
                    var tmp = new VariableDefinition(module.TypeSystem.Object);
                    var def = new VariableDefinition(ret is ByReferenceType || ret is PointerType ? module.TypeSystem.IntPtr : ret);
                    s.Body.Variables.Add(tmp);
                    s.Body.Variables.Add(def);
                    var fallback = il.Create(OpCodes.Ldloca, def);
                    il.Emit(OpCodes.Stloc, tmp);
                    if (!(ret is ByReferenceType) && !(ret is PointerType))
                    {
                        il.Emit(OpCodes.Ldloc, tmp);
                        il.Emit(OpCodes.Isinst, ret);
                        il.Emit(OpCodes.Brfalse, fallback);
                        il.Emit(OpCodes.Ldloc, tmp);
                        il.Emit(OpCodes.Unbox_Any, ret);
                        il.Emit(OpCodes.Ret);
                    }
                    il.Append(fallback);
                    il.Emit(OpCodes.Initobj, def.VariableType);
                    il.Emit(OpCodes.Ldloc, def);
                    il.Emit(OpCodes.Ret);
                }
                cache[key] = s;
                stubs.Methods.Add(s);
                return s;
            }
        }
    }
}
