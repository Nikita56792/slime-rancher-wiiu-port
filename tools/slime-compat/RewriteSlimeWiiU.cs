// Complete universal Wii U IL rewriter for Slime Rancher 1.2.2 (Unity 2017.1.3f1 -> 5.6.5p4 Wii U).
// Handles:
//   1. Missing 2017.1 -> 5.6.5 APIs:
//      - System.IO.InvalidDataException -> System.IO.IOException
//      - UnityEngine.Analytics.Analytics & AnalyticsResult -> local stub (returns UnsupportedPlatform=7)
//      - UnityEngine.ScreenCapture.CaptureScreenshot -> no-op
//   2. Removes System.Web.Services dependency completely by stubbing MantisConnect & BugReport.Submit
//   3. Disables PC-only native plugins cleanly:
//      - SteamManager / SteamDirector / Discord / GifRecorder
//      - InControl.NativeInputDeviceManager.Enable -> false
//      - InControl.XInputDeviceManager.Enable -> no-op
//   4. Injects WiiUPort.WiiUInControlDevice & WiiUPort.WiiUSlimeRuntime from SlimeWiiUHelper.dll:
//      - Hooks InControl.InputManager.SetupInternal -> attaches WiiUInControlDevice (GamePad + Pro)
//      - Hooks GameContext.Awake -> installs WiiUSlimeRuntime (FPS/Mem telemetry + Wii U scene tuning)
//      - Redirects Input.anyKey / Input.anyKeyDown -> WiiUInControlDevice
//   5. Wii U Cafe OS filesystem & engine fixes:
//      - FileStorageProvider.SavePath() -> "/$SAVE/SlimeRancher"
//      - CreditsUI.CreateCreditsScrollPrefab() -> uses "/vol/content/Data/StreamingAssets"
//      - Guards all Directory.CreateDirectory(string) with Directory.Exists(string)
//      - Environment.ProcessorCount -> UnityEngine.SystemInfo.processorCount
//      - Disables RenderTexture.useMipMap = true
//      - Devirtualizes generic virtual/interface calls (avoids PPC IMT fail trap)
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

public static class RewriteSlimeWiiU
{
    private static IEnumerable<TypeDefinition> AllTypes(IEnumerable<TypeDefinition> types)
    {
        foreach (var t in types)
        {
            yield return t;
            foreach (var n in AllTypes(t.NestedTypes))
                yield return n;
        }
    }

    private static TypeReference RebindType(
        ModuleDefinition targetMod,
        TypeReference tr,
        Dictionary<TypeDefinition, TypeDefinition> typeMap,
        Dictionary<string, TypeDefinition> targetTypesByFullName)
    {
        if (tr == null) return null;
        if (tr is TypeDefinition td && typeMap.TryGetValue(td, out var mapped))
            return mapped;
        if (tr is ArrayType at)
            return new ArrayType(RebindType(targetMod, at.ElementType, typeMap, targetTypesByFullName), at.Rank);
        if (tr is ByReferenceType brt)
            return new ByReferenceType(RebindType(targetMod, brt.ElementType, typeMap, targetTypesByFullName));
        if (tr is GenericInstanceType git)
        {
            var ng = new GenericInstanceType(RebindType(targetMod, git.ElementType, typeMap, targetTypesByFullName));
            foreach (var ga in git.GenericArguments)
                ng.GenericArguments.Add(RebindType(targetMod, ga, typeMap, targetTypesByFullName));
            return ng;
        }
        if (tr.Scope != null && tr.Scope.Name == targetMod.Assembly.Name.Name &&
            targetTypesByFullName.TryGetValue(tr.FullName, out var localTd))
        {
            return localTd;
        }
        return targetMod.ImportReference(tr);
    }

    private static MethodReference RebindMethod(
        ModuleDefinition targetMod,
        MethodReference mr,
        Dictionary<TypeDefinition, TypeDefinition> typeMap,
        Dictionary<MethodDefinition, MethodDefinition> methodMap,
        Dictionary<string, TypeDefinition> targetTypesByFullName)
    {
        if (mr is MethodDefinition md && methodMap.TryGetValue(md, out var mapped))
            return mapped;
        if (mr is GenericInstanceMethod gim)
        {
            var ng = new GenericInstanceMethod(RebindMethod(targetMod, gim.ElementMethod, typeMap, methodMap, targetTypesByFullName));
            foreach (var ga in gim.GenericArguments)
                ng.GenericArguments.Add(RebindType(targetMod, ga, typeMap, targetTypesByFullName));
            return ng;
        }
        var decl = mr.DeclaringType;
        if (decl != null && decl.Scope != null && decl.Scope.Name == targetMod.Assembly.Name.Name &&
            targetTypesByFullName.TryGetValue(decl.FullName, out var localTd))
        {
            // Find matching MethodDefinition in target Assembly-CSharp
            var cur = localTd;
            while (cur != null)
            {
                foreach (var cand in cur.Methods)
                {
                    if (cand.Name == mr.Name && cand.Parameters.Count == mr.Parameters.Count)
                    {
                        bool ok = true;
                        for (int i = 0; i < cand.Parameters.Count; i++)
                        {
                            if (cand.Parameters[i].ParameterType.FullName != mr.Parameters[i].ParameterType.FullName)
                            {
                                ok = false;
                                break;
                            }
                        }
                        if (ok) return cand;
                    }
                }
                if (cur.BaseType != null && targetTypesByFullName.TryGetValue(cur.BaseType.FullName, out var parentTd))
                    cur = parentTd;
                else
                    break;
            }
        }
        return targetMod.ImportReference(mr);
    }

    private static FieldReference RebindField(
        ModuleDefinition targetMod,
        FieldReference fr,
        Dictionary<TypeDefinition, TypeDefinition> typeMap,
        Dictionary<FieldDefinition, FieldDefinition> fieldMap,
        Dictionary<string, TypeDefinition> targetTypesByFullName)
    {
        if (fr is FieldDefinition fd && fieldMap.TryGetValue(fd, out var mapped))
            return mapped;
        var decl = fr.DeclaringType;
        if (decl != null && decl.Scope != null && decl.Scope.Name == targetMod.Assembly.Name.Name &&
            targetTypesByFullName.TryGetValue(decl.FullName, out var localTd))
        {
            var cur = localTd;
            while (cur != null)
            {
                var found = cur.Fields.FirstOrDefault(f => f.Name == fr.Name);
                if (found != null) return found;
                if (cur.BaseType != null && targetTypesByFullName.TryGetValue(cur.BaseType.FullName, out var parentTd))
                    cur = parentTd;
                else
                    break;
            }
        }
        return targetMod.ImportReference(fr);
    }

    private static TypeDefinition CloneHelperType(
        ModuleDefinition targetMod,
        TypeDefinition srcType,
        Dictionary<TypeDefinition, TypeDefinition> typeMap,
        Dictionary<string, TypeDefinition> targetTypesByFullName)
    {
        var dstType = new TypeDefinition(
            srcType.Namespace,
            srcType.Name,
            srcType.Attributes,
            RebindType(targetMod, srcType.BaseType, typeMap, targetTypesByFullName));
        foreach (var iface in srcType.Interfaces)
            dstType.Interfaces.Add(new InterfaceImplementation(RebindType(targetMod, iface.InterfaceType, typeMap, targetTypesByFullName)));
        targetMod.Types.Add(dstType);
        typeMap[srcType] = dstType;
        targetTypesByFullName[dstType.FullName] = dstType;

        var fieldMap = new Dictionary<FieldDefinition, FieldDefinition>();
        foreach (var f in srcType.Fields)
        {
            var ft = RebindType(targetMod, f.FieldType, typeMap, targetTypesByFullName);
            var nf = new FieldDefinition(f.Name, f.Attributes, ft);
            dstType.Fields.Add(nf);
            fieldMap[f] = nf;
        }

        var methodMap = new Dictionary<MethodDefinition, MethodDefinition>();
        foreach (var m in srcType.Methods)
        {
            var rt = RebindType(targetMod, m.ReturnType, typeMap, targetTypesByFullName);
            var nm = new MethodDefinition(m.Name, m.Attributes, rt) { ImplAttributes = m.ImplAttributes };
            if (m.HasPInvokeInfo && m.PInvokeInfo != null)
            {
                var modName = m.PInvokeInfo.Module.Name;
                var targetModRef = targetMod.ModuleReferences.FirstOrDefault(mr => mr.Name == modName);
                if (targetModRef == null)
                {
                    targetModRef = new ModuleReference(modName);
                    targetMod.ModuleReferences.Add(targetModRef);
                }
                nm.PInvokeInfo = new PInvokeInfo(m.PInvokeInfo.Attributes, m.PInvokeInfo.EntryPoint, targetModRef);
            }
            foreach (var p in m.Parameters)
            {
                var pt = RebindType(targetMod, p.ParameterType, typeMap, targetTypesByFullName);
                nm.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, pt));
            }
            dstType.Methods.Add(nm);
            methodMap[m] = nm;
        }

        foreach (var m in srcType.Methods)
        {
            if (!m.HasBody) continue;
            var nm = methodMap[m];
            nm.Body.InitLocals = m.Body.InitLocals;
            nm.Body.MaxStackSize = m.Body.MaxStackSize;
            foreach (var v in m.Body.Variables)
                nm.Body.Variables.Add(new VariableDefinition(RebindType(targetMod, v.VariableType, typeMap, targetTypesByFullName)));

            var instrMap = new Dictionary<Instruction, Instruction>();
            var dstInstrs = nm.Body.Instructions;
            foreach (var ins in m.Body.Instructions)
            {
                Instruction nins;
                if (ins.Operand == null)
                    nins = Instruction.Create(ins.OpCode);
                else if (ins.Operand is sbyte sb) nins = Instruction.Create(ins.OpCode, sb);
                else if (ins.Operand is byte b) nins = Instruction.Create(ins.OpCode, b);
                else if (ins.Operand is int i32) nins = Instruction.Create(ins.OpCode, i32);
                else if (ins.Operand is long i64) nins = Instruction.Create(ins.OpCode, i64);
                else if (ins.Operand is float f32) nins = Instruction.Create(ins.OpCode, f32);
                else if (ins.Operand is double f64) nins = Instruction.Create(ins.OpCode, f64);
                else if (ins.Operand is string s) nins = Instruction.Create(ins.OpCode, s);
                else if (ins.Operand is ParameterDefinition pd) nins = Instruction.Create(ins.OpCode, nm.Parameters[pd.Index]);
                else if (ins.Operand is VariableDefinition vd) nins = Instruction.Create(ins.OpCode, nm.Body.Variables[vd.Index]);
                else if (ins.Operand is FieldReference fr)
                    nins = Instruction.Create(ins.OpCode, RebindField(targetMod, fr, typeMap, fieldMap, targetTypesByFullName));
                else if (ins.Operand is MethodReference mr)
                    nins = Instruction.Create(ins.OpCode, RebindMethod(targetMod, mr, typeMap, methodMap, targetTypesByFullName));
                else if (ins.Operand is TypeReference tr)
                    nins = Instruction.Create(ins.OpCode, RebindType(targetMod, tr, typeMap, targetTypesByFullName));
                else if (ins.Operand is Instruction)
                    nins = Instruction.Create(ins.OpCode, Instruction.Create(OpCodes.Nop));
                else if (ins.Operand is Instruction[])
                    nins = Instruction.Create(ins.OpCode, new Instruction[0]);
                else
                    throw new NotSupportedException("Unsupported IL operand: " + ins.Operand.GetType().FullName);

                instrMap[ins] = nins;
                dstInstrs.Add(nins);
            }
            foreach (var ins in m.Body.Instructions)
            {
                if (ins.Operand is Instruction target)
                    instrMap[ins].Operand = instrMap[target];
                else if (ins.Operand is Instruction[] targets)
                    instrMap[ins].Operand = targets.Select(t => instrMap[t]).ToArray();
            }
        }
        return dstType;
    }

    private static void ClearMethodToRet(MethodDefinition m)
    {
        if (m == null || !m.HasBody) return;
        m.Body.ExceptionHandlers.Clear();
        m.Body.Variables.Clear();
        m.Body.Instructions.Clear();
        var il = m.Body.GetILProcessor();
        if (m.ReturnType.FullName == "System.Boolean" || m.ReturnType.FullName == "System.Int32")
            il.Append(il.Create(OpCodes.Ldc_I4_0));
        else if (m.ReturnType.FullName != "System.Void")
            il.Append(il.Create(OpCodes.Ldnull));
        il.Append(il.Create(OpCodes.Ret));
    }

    private static void ClearMethodToString(MethodDefinition m, string val)
    {
        if (m == null || !m.HasBody) return;
        m.Body.ExceptionHandlers.Clear();
        m.Body.Variables.Clear();
        m.Body.Instructions.Clear();
        var il = m.Body.GetILProcessor();
        il.Append(il.Create(OpCodes.Ldstr, val));
        il.Append(il.Create(OpCodes.Ret));
    }

    private static void PatchAnalytics(ModuleDefinition module)
    {
        var refs = module.GetTypeReferences()
            .Where(t => t.Namespace == "UnityEngine.Analytics" &&
                        (t.Name == "Analytics" || t.Name == "AnalyticsResult") &&
                        t.Scope is AssemblyNameReference anr && anr.Name == "UnityEngine")
            .ToArray();
        if (refs.Length == 0) return;

        var enumBase = new TypeReference("System", "Enum", module, module.TypeSystem.CoreLibrary);
        var resultEnum = new TypeDefinition("UnityEngine.Analytics", "AnalyticsResult",
            TypeAttributes.Public | TypeAttributes.Sealed, enumBase);
        resultEnum.Fields.Add(new FieldDefinition("value__",
            FieldAttributes.Public | FieldAttributes.SpecialName | FieldAttributes.RTSpecialName,
            module.TypeSystem.Int32));
        string[] names = { "Ok", "NotInitialized", "AnalyticsDisabled", "TooManyItems",
                           "SizeLimitReached", "TooManyRequests", "InvalidData", "UnsupportedPlatform" };
        for (int i = 0; i < names.Length; i++)
        {
            var f = new FieldDefinition(names[i],
                FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault,
                resultEnum) { Constant = i };
            resultEnum.Fields.Add(f);
        }

        var analytics = new TypeDefinition("UnityEngine.Analytics", "Analytics",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed,
            module.TypeSystem.Object);

        // Create matching CustomEvent overloads for every MemberReference used
        var seenSigs = new HashSet<string>();
        foreach (var mr in module.GetMemberReferences().OfType<MethodReference>()
            .Where(m => m.DeclaringType != null && m.DeclaringType.Namespace == "UnityEngine.Analytics" && m.DeclaringType.Name == "Analytics"))
        {
            string sig = mr.Name + "(" + string.Join(",", mr.Parameters.Select(p => p.ParameterType.FullName)) + ")";
            if (!seenSigs.Add(sig)) continue;
            var md = new MethodDefinition(mr.Name,
                MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                resultEnum);
            foreach (var p in mr.Parameters)
                md.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, p.ParameterType));
            var il = md.Body.GetILProcessor();
            il.Append(il.Create(OpCodes.Ldc_I4_7)); // UnsupportedPlatform
            il.Append(il.Create(OpCodes.Ret));
            analytics.Methods.Add(md);
        }

        module.Types.Add(resultEnum);
        module.Types.Add(analytics);
        foreach (var r in refs) r.Scope = module;
        Console.WriteLine("Patched UnityEngine.Analytics: added local stub with " + analytics.Methods.Count + " CustomEvent overloads");
    }

    private static void PatchInvalidDataException(ModuleDefinition module)
    {
        var ioExType = new TypeReference("System.IO", "IOException", module, module.TypeSystem.CoreLibrary);
        var ioExCtor = new MethodReference(".ctor", module.TypeSystem.Void, ioExType) { HasThis = true };
        ioExCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

        int count = 0;
        foreach (var t in AllTypes(module.Types))
        {
            foreach (var m in t.Methods)
            {
                if (!m.HasBody) continue;
                foreach (var ins in m.Body.Instructions)
                {
                    if (ins.Operand is MethodReference mr &&
                        mr.DeclaringType != null &&
                        mr.DeclaringType.FullName == "System.IO.InvalidDataException" &&
                        mr.Name == ".ctor")
                    {
                        ins.Operand = ioExCtor;
                        count++;
                    }
                }
            }
        }
        Console.WriteLine("Replaced System.IO.InvalidDataException -> System.IO.IOException at " + count + " site(s)");
    }

    private static void PatchScreenCapture(ModuleDefinition module)
    {
        int count = 0;
        foreach (var t in AllTypes(module.Types))
        {
            foreach (var m in t.Methods)
            {
                if (!m.HasBody) continue;
                var il = m.Body.GetILProcessor();
                foreach (var ins in m.Body.Instructions.ToArray())
                {
                    if (ins.Operand is MethodReference mr &&
                        mr.DeclaringType != null &&
                        mr.DeclaringType.FullName == "UnityEngine.ScreenCapture")
                    {
                        // Pop all arguments and replace call with Nop
                        for (int i = 0; i < mr.Parameters.Count; i++)
                            il.InsertBefore(ins, il.Create(OpCodes.Pop));
                        il.Replace(ins, il.Create(OpCodes.Nop));
                        count++;
                    }
                }
            }
        }
        // Also neuter GameContext.TakeScreenshot / TakeGifScreenshot
        var gc = module.Types.FirstOrDefault(t => t.FullName == "GameContext");
        if (gc != null)
        {
            ClearMethodToRet(gc.Methods.FirstOrDefault(m => m.Name == "TakeScreenshot"));
            ClearMethodToRet(gc.Methods.FirstOrDefault(m => m.Name == "TakeGifScreenshot"));
        }
        Console.WriteLine("Stubbed UnityEngine.ScreenCapture at " + count + " site(s)");
    }

    private static void StripMantisAndWebServices(ModuleDefinition module)
    {
        // Stub BugReport.Submit so MantisConnect is never instantiated
        var bugReport = module.Types.FirstOrDefault(t => t.FullName == "BugReport");
        if (bugReport != null)
        {
            foreach (var m in bugReport.Methods.Where(x => x.Name == "Submit" || x.Name.Contains("Mantis")))
                ClearMethodToRet(m);
            foreach (var nt in bugReport.NestedTypes)
                foreach (var m in nt.Methods.Where(x => !x.IsConstructor))
                    ClearMethodToRet(m);
        }

        // Neutralize MantisConnect (reparent to System.Object, strip WebService attributes, stub all methods)
        var mantis = module.Types.FirstOrDefault(t => t.FullName == "MantisConnect");
        if (mantis != null)
        {
            mantis.BaseType = module.TypeSystem.Object;
            mantis.CustomAttributes.Clear();
            var objCtor = new MethodReference(".ctor", module.TypeSystem.Void, module.TypeSystem.Object) { HasThis = true };
            foreach (var m in mantis.Methods)
            {
                m.CustomAttributes.Clear();
                if (!m.HasBody) continue;
                m.Body.ExceptionHandlers.Clear();
                m.Body.Variables.Clear();
                m.Body.Instructions.Clear();
                var il = m.Body.GetILProcessor();
                if (m.IsConstructor && !m.IsStatic)
                {
                    il.Append(il.Create(OpCodes.Ldarg_0));
                    il.Append(il.Create(OpCodes.Call, objCtor));
                    il.Append(il.Create(OpCodes.Ret));
                }
                else
                {
                    if (m.ReturnType.FullName == "System.Void") { }
                    else if (m.ReturnType.IsValueType)
                    {
                        var loc = new VariableDefinition(m.ReturnType);
                        m.Body.Variables.Add(loc);
                        m.Body.InitLocals = true;
                        il.Append(il.Create(OpCodes.Ldloca, loc));
                        il.Append(il.Create(OpCodes.Initobj, m.ReturnType));
                        il.Append(il.Create(OpCodes.Ldloc, loc));
                    }
                    else
                    {
                        il.Append(il.Create(OpCodes.Ldnull));
                    }
                    il.Append(il.Create(OpCodes.Ret));
                }
            }
            // Strip any remaining Web.Services custom attributes anywhere in assembly
            foreach (var t in AllTypes(module.Types))
            {
                for (int i = t.CustomAttributes.Count - 1; i >= 0; i--)
                    if (t.CustomAttributes[i].AttributeType.Scope.Name == "System.Web.Services")
                        t.CustomAttributes.RemoveAt(i);
                foreach (var m in t.Methods)
                    for (int i = m.CustomAttributes.Count - 1; i >= 0; i--)
                        if (m.CustomAttributes[i].AttributeType.Scope.Name == "System.Web.Services")
                            m.CustomAttributes.RemoveAt(i);
            }
            // Remove System.Web.Services AssemblyRef if no longer referenced
            var webRef = module.AssemblyReferences.FirstOrDefault(a => a.Name == "System.Web.Services");
            if (webRef != null) module.AssemblyReferences.Remove(webRef);
            Console.WriteLine("Stripped MantisConnect & System.Web.Services dependency completely");
        }
    }

    private static void DisablePCServices(ModuleDefinition module)
    {
        // SteamManager
        var sm = module.Types.FirstOrDefault(t => t.FullName == "SteamManager");
        if (sm != null)
        {
            foreach (var mn in new[] { "Awake", "OnEnable", "Update", "OnDestroy", "OnDisable" })
                ClearMethodToRet(sm.Methods.FirstOrDefault(m => m.Name == mn));
            var getInit = sm.Methods.FirstOrDefault(m => m.Name == "get_Initialized");
            ClearMethodToRet(getInit);
        }
        // SteamDirector
        var sd = module.Types.FirstOrDefault(t => t.FullName == "SteamDirector");
        if (sd != null)
        {
            foreach (var m in sd.Methods.Where(x => !x.IsConstructor && x.HasBody))
                ClearMethodToRet(m);
        }
        // Discord
        var disc = module.Types.FirstOrDefault(t => t.FullName == "Discord");
        if (disc != null)
        {
            foreach (var m in disc.Methods.Where(x => !x.IsConstructor && x.HasBody))
                ClearMethodToRet(m);
        }
        // GifRecorder (uses RenderTexture + Texture2D.ReadPixels)
        var gif = module.Types.FirstOrDefault(t => t.FullName == "GifRecorder");
        if (gif != null)
        {
            foreach (var mn in new[] { "Update", "LateUpdate", "TakeScreenshot", "SaveGif" })
                ClearMethodToRet(gif.Methods.FirstOrDefault(m => m.Name == mn));
        }
        // InControl PC native managers (InControlNative.dll & XInputInterface*.dll)
        var nativeMgr = module.Types.FirstOrDefault(t => t.FullName == "InControl.NativeInputDeviceManager");
        if (nativeMgr != null)
            ClearMethodToRet(nativeMgr.Methods.FirstOrDefault(m => m.Name == "Enable"));
        var xinputMgr = module.Types.FirstOrDefault(t => t.FullName == "InControl.XInputDeviceManager");
        if (xinputMgr != null)
            ClearMethodToRet(xinputMgr.Methods.FirstOrDefault(m => m.Name == "Enable"));

        // InControl.Utility.GetWindowsVersion() -> return "WiiU" (avoids Environment.OSVersion quirks)
        var icUtil = module.Types.FirstOrDefault(t => t.FullName == "InControl.Utility");
        if (icUtil != null)
            ClearMethodToString(icUtil.Methods.FirstOrDefault(m => m.Name == "GetWindowsVersion"), "WiiU");

        // FileStorageProvider.SavePath() -> "/$SAVE/SlimeRancher"
        var fsp = module.Types.FirstOrDefault(t => t.FullName == "FileStorageProvider");
        if (fsp != null)
            ClearMethodToString(fsp.Methods.FirstOrDefault(m => m.Name == "SavePath"), "/$SAVE/SlimeRancher");

        Console.WriteLine("Disabled Steam/Discord/GifRecorder/InControlNative/XInput & set SavePath=/$SAVE/SlimeRancher");
    }

    private static int FixCreateDirectory(AssemblyDefinition assembly)
    {
        var module = assembly.MainModule;
        MethodDefinition helper = null;
        int count = 0;

        foreach (var type in AllTypes(module.Types).ToArray())
        {
            if (type.FullName == "WiiUPort.WiiUIO") continue;
            foreach (var method in type.Methods)
            {
                if (!method.HasBody) continue;
                foreach (var ins in method.Body.Instructions)
                {
                    if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference mr &&
                        mr.DeclaringType.FullName == "System.IO.Directory" &&
                        mr.Name == "CreateDirectory" &&
                        mr.Parameters.Count == 1 &&
                        mr.Parameters[0].ParameterType.FullName == "System.String")
                    {
                        if (helper == null)
                        {
                            var holder = new TypeDefinition("WiiUPort", "WiiUIO",
                                TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
                                module.TypeSystem.Object);
                            module.Types.Add(holder);

                            var dirType = mr.DeclaringType;
                            var dirInfoType = mr.ReturnType;
                            var existsRef = new MethodReference("Exists", module.TypeSystem.Boolean, dirType);
                            existsRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
                            var dirInfoCtor = new MethodReference(".ctor", module.TypeSystem.Void, dirInfoType) { HasThis = true };
                            dirInfoCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

                            helper = new MethodDefinition("SafeCreateDirectory",
                                MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                                dirInfoType);
                            helper.Parameters.Add(new ParameterDefinition("path", ParameterAttributes.None, module.TypeSystem.String));
                            var il = helper.Body.GetILProcessor();
                            var doCreate = il.Create(OpCodes.Ldarg_0);
                            il.Append(il.Create(OpCodes.Ldarg_0));
                            il.Append(il.Create(OpCodes.Call, existsRef));
                            il.Append(il.Create(OpCodes.Brfalse, doCreate));
                            il.Append(il.Create(OpCodes.Ldarg_0));
                            il.Append(il.Create(OpCodes.Newobj, dirInfoCtor));
                            il.Append(il.Create(OpCodes.Ret));
                            il.Append(doCreate);
                            il.Append(il.Create(OpCodes.Call, mr));
                            il.Append(il.Create(OpCodes.Ret));
                            holder.Methods.Add(helper);
                        }
                        ins.Operand = helper;
                        count++;
                    }
                }
            }
        }
        return count;
    }

    private static int RedirectProcessorCount(AssemblyDefinition assembly)
    {
        var module = assembly.MainModule;
        MethodReference sysInfoProcCount = null;
        int count = 0;
        foreach (var type in AllTypes(module.Types))
        {
            foreach (var method in type.Methods)
            {
                if (!method.HasBody) continue;
                foreach (var ins in method.Body.Instructions)
                {
                    if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt) &&
                        ins.Operand is MethodReference mr &&
                        mr.DeclaringType.FullName == "System.Environment" &&
                        mr.Name == "get_ProcessorCount" &&
                        !mr.HasParameters)
                    {
                        if (sysInfoProcCount == null)
                        {
                            var unityRef = module.AssemblyReferences.FirstOrDefault(a => a.Name == "UnityEngine");
                            if (unityRef == null) return 0;
                            var sysInfoType = new TypeReference("UnityEngine", "SystemInfo", module, unityRef);
                            sysInfoProcCount = new MethodReference("get_processorCount", module.TypeSystem.Int32, sysInfoType);
                        }
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = sysInfoProcCount;
                        count++;
                    }
                }
            }
        }
        return count;
    }

    private static int DisableRenderTextureMips(AssemblyDefinition assembly)
    {
        int count = 0;
        foreach (var type in AllTypes(assembly.MainModule.Types))
        {
            foreach (var method in type.Methods)
            {
                if (!method.HasBody) continue;
                var instrs = method.Body.Instructions;
                for (int i = 0; i < instrs.Count; i++)
                {
                    var ins = instrs[i];
                    if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt) &&
                        ins.Operand is MethodReference mr &&
                        mr.DeclaringType.FullName == "UnityEngine.RenderTexture" &&
                        (mr.Name == "set_useMipMap" || mr.Name == "set_autoGenerateMips") &&
                        mr.Parameters.Count == 1)
                    {
                        if (i > 0 && instrs[i - 1].OpCode == OpCodes.Ldc_I4_1)
                        {
                            instrs[i - 1].OpCode = OpCodes.Ldc_I4_0;
                            count++;
                        }
                        else if (i > 0 && instrs[i - 1].OpCode == OpCodes.Ldc_I4_0) { }
                        else
                        {
                            var il = method.Body.GetILProcessor();
                            il.InsertBefore(ins, il.Create(OpCodes.Pop));
                            il.InsertBefore(ins, il.Create(OpCodes.Ldc_I4_0));
                            i += 2;
                            count++;
                        }
                    }
                }
            }
        }
        return count;
    }

    // --- Generic virtual devirtualizer (prevents PPC Full-AOT IMT fail traps) ---
    private static bool TypeInheritsFrom(TypeDefinition t, TypeDefinition targetBase)
    {
        var cur = t;
        while (cur != null)
        {
            if (cur == targetBase) return true;
            if (cur.BaseType == null) break;
            try { cur = cur.BaseType.Resolve(); } catch { break; }
        }
        return false;
    }

    private static bool TypeImplementsInterface(TypeDefinition t, TypeDefinition iface)
    {
        var cur = t;
        while (cur != null)
        {
            foreach (var ii in cur.Interfaces)
            {
                try { if (ii.InterfaceType.Resolve() == iface) return true; } catch { }
            }
            if (cur.BaseType == null) break;
            try { cur = cur.BaseType.Resolve(); } catch { break; }
        }
        return false;
    }

    private static int InheritanceDepth(TypeDefinition t)
    {
        int d = 0;
        var cur = t;
        while (cur != null && cur.BaseType != null)
        {
            d++;
            try { cur = cur.BaseType.Resolve(); } catch { break; }
        }
        return d;
    }

    private static bool SignatureMatches(MethodDefinition a, MethodDefinition b)
    {
        if (a.GenericParameters.Count != b.GenericParameters.Count) return false;
        if (a.Parameters.Count != b.Parameters.Count) return false;
        for (int i = 0; i < a.Parameters.Count; i++)
        {
            var pa = a.Parameters[i].ParameterType;
            var pb = b.Parameters[i].ParameterType;
            if (pa.IsGenericParameter && pb.IsGenericParameter)
            {
                if (((GenericParameter)pa).Position != ((GenericParameter)pb).Position) return false;
            }
            else if (pa.FullName != pb.FullName) return false;
        }
        return true;
    }

    private static MethodDefinition FindConcreteImplementation(TypeDefinition concreteType, MethodDefinition targetDef)
    {
        var cur = concreteType;
        while (cur != null)
        {
            foreach (var m in cur.Methods)
            {
                if (m.IsAbstract || !m.HasBody) continue;
                foreach (var ov in m.Overrides)
                {
                    try { if (ov.Resolve() == targetDef) return m; } catch { }
                }
            }
            foreach (var m in cur.Methods)
            {
                if (m.IsAbstract || !m.HasBody || m.IsStatic) continue;
                if (m.Name == targetDef.Name && SignatureMatches(m, targetDef)) return m;
            }
            if (cur.BaseType == null) break;
            try { cur = cur.BaseType.Resolve(); } catch { break; }
        }
        return null;
    }

    private static TypeReference RemapGenericParams(TypeReference tr, MethodDefinition oldOwner, MethodDefinition newOwner)
    {
        if (tr is GenericParameter gp && gp.Owner == oldOwner)
            return newOwner.GenericParameters[gp.Position];
        if (tr is GenericInstanceType git)
        {
            var ng = new GenericInstanceType(RemapGenericParams(git.ElementType, oldOwner, newOwner));
            foreach (var arg in git.GenericArguments)
                ng.GenericArguments.Add(RemapGenericParams(arg, oldOwner, newOwner));
            return ng;
        }
        if (tr is ArrayType at)
            return new ArrayType(RemapGenericParams(at.ElementType, oldOwner, newOwner), at.Rank);
        if (tr is ByReferenceType brt)
            return new ByReferenceType(RemapGenericParams(brt.ElementType, oldOwner, newOwner));
        return tr;
    }

    private static int DevirtualizeGenericVirtualCalls(AssemblyDefinition assembly)
    {
        var module = assembly.MainModule;
        var allTypes = AllTypes(module.Types).ToList();
        var helpers = new Dictionary<MethodDefinition, MethodDefinition>();
        TypeDefinition dispatchType = null;
        int helperIndex = 0;
        int rewritten = 0;

        MethodReference nreCtor = null;
        MethodReference nseCtor = null;

        foreach (var type in allTypes)
        {
            foreach (var method in type.Methods)
            {
                if (!method.HasBody) continue;
                foreach (var ins in method.Body.Instructions)
                {
                    if (ins.OpCode != OpCodes.Callvirt) continue;
                    if (!(ins.Operand is GenericInstanceMethod gim)) continue;
                    MethodDefinition def;
                    try { def = gim.ElementMethod.Resolve(); } catch { continue; }
                    if (def == null || !(def.IsVirtual || def.IsAbstract) || !def.HasGenericParameters) continue;
                    if (def.DeclaringType.HasGenericParameters || def.Module != module) continue;

                    if (!helpers.TryGetValue(def, out var helper))
                    {
                        var candidates = new List<Tuple<TypeDefinition, MethodDefinition>>();
                        foreach (var ct in allTypes)
                        {
                            if (ct.IsInterface || ct.IsAbstract || ct.HasGenericParameters) continue;
                            bool matchesType = def.DeclaringType.IsInterface
                                ? TypeImplementsInterface(ct, def.DeclaringType)
                                : TypeInheritsFrom(ct, def.DeclaringType);
                            if (!matchesType) continue;
                            var impl = FindConcreteImplementation(ct, def);
                            if (impl != null) candidates.Add(Tuple.Create(ct, impl));
                        }
                        if (candidates.Count == 0) continue;
                        candidates.Sort((a, b) => InheritanceDepth(b.Item1).CompareTo(InheritanceDepth(a.Item1)));

                        if (dispatchType == null)
                        {
                            dispatchType = new TypeDefinition(
                                "WiiUPort", "GenericVirtualDispatch",
                                TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
                                module.TypeSystem.Object);
                            module.Types.Add(dispatchType);
                            var nreT = new TypeReference("System", "NullReferenceException", module, module.TypeSystem.CoreLibrary);
                            nreCtor = new MethodReference(".ctor", module.TypeSystem.Void, nreT) { HasThis = true };
                            var nseT = new TypeReference("System", "NotSupportedException", module, module.TypeSystem.CoreLibrary);
                            nseCtor = new MethodReference(".ctor", module.TypeSystem.Void, nseT) { HasThis = true };
                        }

                        helper = new MethodDefinition(
                            "Dispatch_" + (helperIndex++) + "_" + def.Name,
                            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                            module.TypeSystem.Void);
                        foreach (var gp in def.GenericParameters)
                            helper.GenericParameters.Add(new GenericParameter(gp.Name, helper) { Attributes = gp.Attributes });
                        for (int gi = 0; gi < def.GenericParameters.Count; gi++)
                            foreach (var c in def.GenericParameters[gi].Constraints)
                                helper.GenericParameters[gi].Constraints.Add(
                                    new GenericParameterConstraint(RemapGenericParams(c.ConstraintType, def, helper)));
                        helper.ReturnType = RemapGenericParams(def.ReturnType, def, helper);
                        helper.Parameters.Add(new ParameterDefinition("self", ParameterAttributes.None, def.DeclaringType));
                        foreach (var p in def.Parameters)
                            helper.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, RemapGenericParams(p.ParameterType, def, helper)));

                        var il = helper.Body.GetILProcessor();
                        var nonNull = il.Create(OpCodes.Nop);
                        il.Append(il.Create(OpCodes.Ldarg_0));
                        il.Append(il.Create(OpCodes.Brtrue, nonNull));
                        il.Append(il.Create(OpCodes.Newobj, nreCtor));
                        il.Append(il.Create(OpCodes.Throw));
                        il.Append(nonNull);

                        foreach (var cand in candidates)
                        {
                            var ct = cand.Item1;
                            var impl = cand.Item2;
                            var nextLbl = il.Create(OpCodes.Nop);
                            il.Append(il.Create(OpCodes.Ldarg_0));
                            il.Append(il.Create(OpCodes.Isinst, ct));
                            il.Append(il.Create(OpCodes.Dup));
                            il.Append(il.Create(OpCodes.Brfalse, nextLbl));
                            for (int pi = 1; pi < helper.Parameters.Count; pi++)
                                il.Append(il.Create(OpCodes.Ldarg, helper.Parameters[pi]));
                            var implGim = new GenericInstanceMethod(impl);
                            foreach (var hgp in helper.GenericParameters) implGim.GenericArguments.Add(hgp);
                            il.Append(il.Create(OpCodes.Call, implGim));
                            il.Append(il.Create(OpCodes.Ret));
                            il.Append(nextLbl);
                            il.Append(il.Create(OpCodes.Pop));
                        }
                        il.Append(il.Create(OpCodes.Newobj, nseCtor));
                        il.Append(il.Create(OpCodes.Throw));

                        dispatchType.Methods.Add(helper);
                        helpers[def] = helper;
                        Console.WriteLine("  Devirtualized " + def.FullName + " (" + candidates.Count + " impls)");
                    }

                    var newCall = new GenericInstanceMethod(helper);
                    foreach (var ga in gim.GenericArguments) newCall.GenericArguments.Add(ga);
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = newCall;
                    rewritten++;
                }
            }
        }
        return rewritten;
    }

    public static int Main(string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine("Usage: RewriteSlimeWiiU (main|generic) INPUT.dll HELPER.dll OUTPUT.dll");
            return 2;
        }
        string mode = args[0];
        string inPath = Path.GetFullPath(args[1]);
        string helperPath = Path.GetFullPath(args[2]);
        string outPath = Path.GetFullPath(args[3]);
        if (inPath == outPath) throw new ArgumentException("Input and output must differ");

        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetDirectoryName(inPath));
        resolver.AddSearchDirectory(Path.GetDirectoryName(helperPath));
        var assembly = AssemblyDefinition.ReadAssembly(inPath, new ReaderParameters { AssemblyResolver = resolver });
        var module = assembly.MainModule;

        if (mode == "main")
        {
            PatchAnalytics(module);
            PatchInvalidDataException(module);
            PatchScreenCapture(module);
            StripMantisAndWebServices(module);
            DisablePCServices(module);

            // Inject WiiUInControlDevice & WiiUSlimeRuntime from SlimeWiiUHelper.dll
            var helperAsm = AssemblyDefinition.ReadAssembly(helperPath, new ReaderParameters { AssemblyResolver = resolver });
            var targetTypes = new Dictionary<string, TypeDefinition>();
            foreach (var t in AllTypes(module.Types))
                targetTypes[t.FullName] = t;
            var typeMap = new Dictionary<TypeDefinition, TypeDefinition>();

            var srcDev = helperAsm.MainModule.Types.Single(t => t.FullName == "WiiUPort.WiiUInControlDevice");
            var wiiuDev = CloneHelperType(module, srcDev, typeMap, targetTypes);
            var attachDev = wiiuDev.Methods.Single(m => m.Name == "AttachWiiUDevice");
            var getAnyKeyDown = wiiuDev.Methods.Single(m => m.Name == "GetAnyKeyDown");
            var getAnyKey = wiiuDev.Methods.Single(m => m.Name == "GetAnyKey");
            var getCursorLocked = wiiuDev.Methods.Single(m => m.Name == "GetCursorLocked");
            var setCursorLocked = wiiuDev.Methods.Single(m => m.Name == "SetCursorLocked");

            var srcRt = helperAsm.MainModule.Types.Single(t => t.FullName == "WiiUPort.WiiUSlimeRuntime");
            var wiiuRt = CloneHelperType(module, srcRt, typeMap, targetTypes);
            var installOn = wiiuRt.Methods.Single(m => m.Name == "InstallOn");
            var detachCams = wiiuRt.Methods.Single(m => m.Name == "DetachSceneCameras");
            var prepWorldLoad = wiiuRt.Methods.Single(m => m.Name == "PrepareWorldLoad");
            var fastLoadWorld = wiiuRt.Methods.Single(m => m.Name == "FastLoadWorldScene");
            var fastSyncMainMenu = wiiuRt.Methods.Single(m => m.Name == "FastSyncLoadMainMenu");
            var waitSplashFrame = wiiuRt.Methods.Single(m => m.Name == "WaitStandaloneStartSplashFrame");
            var clampPoolSize = wiiuRt.Methods.Single(m => m.Name == "ClampPoolSize");
            var fixOptionsDefaults = wiiuRt.Methods.Single(m => m.Name == "FixOptionsDefaults");
            var applySafeQuality = wiiuRt.Methods.Single(m => m.Name == "ApplySafeQualityLevel");
            var speedupLogo = wiiuRt.Methods.Single(m => m.Name == "SpeedupCompanyLogo");
            var clampAudioSys = wiiuRt.Methods.Single(m => m.Name == "ClampAudioSystem");
            var enforce30Fps = wiiuRt.Methods.Single(m => m.Name == "Enforce30FpsLock");
            var shouldUpdAmb = wiiuRt.Methods.Single(m => m.Name == "ShouldUpdateAmbianceZone");
            var safeSetActive = wiiuRt.Methods.Single(m => m.Name == "SafeSetActive");

            var srcFast = helperAsm.MainModule.Types.Single(t => t.FullName == "WiiUPort.WiiUFastRuntime");
            var wiiuFast = CloneHelperType(module, srcFast, typeMap, targetTypes);
            var beginRubber = wiiuFast.Methods.Single(m => m.Name == "BeginRubberSlime");
            var stepRubber = wiiuFast.Methods.Single(m => m.Name == "StepRubberBone");
            var fastRadius = wiiuFast.Methods.Single(m => m.Name == "RadiusOfObject");
            var fastPlayFx = wiiuFast.Methods.Single(m => m.Name == "PlayFX");
            var fastCellGetId = wiiuFast.Methods.Single(m => m.Name == "CellDirectorGetById");
            var fastCellGetIds = wiiuFast.Methods.Single(m => m.Name == "CellDirectorGetByIds");
            var fastNonIgnAnim = wiiuFast.Methods.Single(m => m.Name == "GetNonignoredAnimalCount");
            var fastTrackClean = wiiuFast.Methods.Single(m => m.Name == "TrackCollisionsClean");
            var shouldRefreshDist = wiiuFast.Methods.Single(m => m.Name == "ShouldRefreshDistToGround");
            var fwdCtrlHit = wiiuFast.Methods.Single(m => m.Name == "ForwardControllerHit");
            var cellGetByDict = wiiuFast.Methods.Single(m => m.Name == "CellDirectorGetByDict");
            var copyPhaseSites = wiiuFast.Methods.Single(m => m.Name == "CopyPhaseSites");
            var pickPhaseSiteAt = wiiuFast.Methods.Single(m => m.Name == "PickPhaseSiteAt");
            var sharedSlimeWeights = wiiuFast.Methods.Single(m => m.Name == "GetSharedSlimeSpawnerWeights");
            var pickSlimeSpawner = wiiuFast.Methods.Single(m => m.Name == "PickSlimeSpawner");
            var sharedAnimSpawners = wiiuFast.Methods.Single(m => m.Name == "GetSharedAnimalSpawners");
            var pickAnimSpawner = wiiuFast.Methods.Single(m => m.Name == "PickAnimalSpawner");
            var entryCount = wiiuFast.Methods.Single(m => m.Name == "EntryCount");
            var canSpawnerSpawn = wiiuFast.Methods.Single(m => m.Name == "CanSpawnerSpawn");
            var clearTrackInt = wiiuFast.Methods.Single(m => m.Name == "ClearTrackIntegrity");
            var sharedGadgetRem = wiiuFast.Methods.Single(m => m.Name == "GetSharedGadgetRemoveList");
            var sharedLiquidBuf = wiiuFast.Methods.Single(m => m.Name == "GetSharedLiquidList");
            var applyVacCols = wiiuFast.Methods.Single(m => m.Name == "ApplyVacColors");
            var shouldRunSlowAmb = wiiuFast.Methods.Single(m => m.Name == "ShouldRunSlowAmbiance");
            var getSlimeRethink = wiiuFast.Methods.Single(m => m.Name == "GetSlimeRethinkInterval");
            var shouldCheckRm = wiiuFast.Methods.Single(m => m.Name == "ShouldCheckRegionMember");
            var shouldSkipGcast = wiiuFast.Methods.Single(m => m.Name == "ShouldSkipGroundCast");
            var shouldRunRetract = wiiuFast.Methods.Single(m => m.Name == "ShouldRunRetraction");
            var shouldRunUiDet = wiiuFast.Methods.Single(m => m.Name == "ShouldRunUIDetector");
            var shouldRunTargRay = wiiuFast.Methods.Single(m => m.Name == "ShouldRunTargetingRay");
            var getSlimeGndInt = wiiuFast.Methods.Single(m => m.Name == "GetSlimeGroundCacheInterval");
            var setGraphicCol = wiiuFast.Methods.Single(m => m.Name == "SetGraphicColor");
            var setCrossScale = wiiuFast.Methods.Single(m => m.Name == "SetCrosshairScale");
            var safeSetEnabled = wiiuFast.Methods.Single(m => m.Name == "SafeSetEnabled");

            var srcTween = helperAsm.MainModule.Types.Single(t => t.FullName == "WiiUPort.WiiUFastTween");
            var wiiuTween = CloneHelperType(module, srcTween, typeMap, targetTypes);
            var fastScaleIn = wiiuTween.Methods.Single(m => m.Name == "ScaleIn");
            var fastScaleOut = wiiuTween.Methods.Single(m => m.Name == "ScaleOut");
            var fastScaleTo = wiiuTween.Methods.Single(m => m.Name == "ScaleTo");

            var srcCas = helperAsm.MainModule.Types.Single(t => t.FullName == "WiiUPort.WiiUAMDCAS");
            CloneHelperType(module, srcCas, typeMap, targetTypes);

            var srcCasBlit = helperAsm.MainModule.Types.Single(t => t.FullName == "WiiUPort.WiiUCasPresentBlit");
            CloneHelperType(module, srcCasBlit, typeMap, targetTypes);

            var srcDrcBlit = helperAsm.MainModule.Types.Single(t => t.FullName == "WiiUPort.WiiUDrcBlit");
            CloneHelperType(module, srcDrcBlit, typeMap, targetTypes);

            var srcLoc = helperAsm.MainModule.Types.Single(t => t.FullName == "WiiUPort.WiiUFastLocalization");
            var wiiuLoc = CloneHelperType(module, srcLoc, typeMap, targetTypes);
            var fastLoadFromText = wiiuLoc.Methods.Single(m => m.Name == "LoadFromText");
            var sameCulture = wiiuLoc.Methods.Single(m => m.Name == "SameCulture");

            var srcFileOps = helperAsm.MainModule.Types.Single(t => t.FullName == "WiiUPort.WiiUFileOps");
            var wiiuFileOps = CloneHelperType(module, srcFileOps, typeMap, targetTypes);
            var safeCopy2 = wiiuFileOps.Methods.Single(m => m.Name == "SafeCopyFile2");
            var safeCopy3 = wiiuFileOps.Methods.Single(m => m.Name == "SafeCopyFile");
            var safeMove2 = wiiuFileOps.Methods.Single(m => m.Name == "SafeMoveFile");
            var flushQuota = wiiuFileOps.Methods.Single(m => m.Name == "FlushSaveQuota");
            var flushQuotaThrottled = wiiuFileOps.Methods.Single(m => m.Name == "FlushSaveQuotaThrottled");
            var seedBundledSaves = wiiuFileOps.Methods.Single(m => m.Name == "SeedBundledSaves");
            var beginActorLoad = wiiuFileOps.Methods.Single(m => m.Name == "BeginActorLoad");
            var shouldLoadActor = wiiuFileOps.Methods.Single(m => m.Name == "ShouldLoadSavedActor");
            var endActorLoad = wiiuFileOps.Methods.Single(m => m.Name == "EndActorLoad");

            var srcGate = helperAsm.MainModule.Types.Single(t => t.FullName == "WiiUPort.WiiUInputFieldGate");
            var wiiuGate = CloneHelperType(module, srcGate, typeMap, targetTypes);
            var installOnNewGame = wiiuGate.Methods.Single(m => m.Name == "InstallOnNewGame");
            var installOnLoadGame = wiiuGate.Methods.Single(m => m.Name == "InstallOnLoadGame");
            var disableNewGameField = wiiuGate.Methods.Single(m => m.Name == "DisableNewGameField");
            var shouldProcessMouse = wiiuGate.Methods.Single(m => m.Name == "ShouldProcessMouse");

            // === RIGHT-STICK CAMERA LOOK FIX ===
            // 1. Back vp_Utility.LockCursor with software static bool (Unity-master.rpx ScreenManager::GetLockCursor always returns None!)
            var vpUtil = module.Types.Single(t => t.FullName == "vp_Utility");
            var getLock = vpUtil.Methods.Single(m => m.Name == "get_LockCursor" && !m.HasParameters);
            getLock.Body.ExceptionHandlers.Clear();
            getLock.Body.Variables.Clear();
            getLock.Body.Instructions.Clear();
            var glil = getLock.Body.GetILProcessor();
            glil.Append(glil.Create(OpCodes.Call, getCursorLocked));
            glil.Append(glil.Create(OpCodes.Ret));

            var setLock = vpUtil.Methods.Single(m => m.Name == "set_LockCursor" && m.Parameters.Count == 1);
            setLock.Body.ExceptionHandlers.Clear();
            setLock.Body.Variables.Clear();
            setLock.Body.Instructions.Clear();
            var slil = setLock.Body.GetILProcessor();
            slil.Append(slil.Create(OpCodes.Ldarg_0));
            slil.Append(slil.Create(OpCodes.Call, setCursorLocked));
            slil.Append(slil.Create(OpCodes.Ret));

            // 2. Patch InputDirector.UsingGamepad() -> always true (prevents touchscreen/mouse from clobbering gamepad look!)
            var inputDir = module.Types.Single(t => t.FullName == "InputDirector");
            var usingGp = inputDir.Methods.Single(m => m.Name == "UsingGamepad" && !m.HasParameters);
            usingGp.Body.ExceptionHandlers.Clear();
            usingGp.Body.Variables.Clear();
            usingGp.Body.Instructions.Clear();
            var ugil = usingGp.Body.GetILProcessor();
            ugil.Append(ugil.Create(OpCodes.Ldc_I4_1));
            ugil.Append(ugil.Create(OpCodes.Ret));
            Console.WriteLine("Patched vp_Utility.LockCursor (software-backed) & InputDirector.UsingGamepad() -> true");

            // === FAST BOOT PATCHES ===
            // 1. CompanyLogoScene.Update(): shorten 5.5s idle logo splash to ~0.15s on frame 0
            var logoScene = module.Types.Single(t => t.FullName == "CompanyLogoScene");
            var logoUpdate = logoScene.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var firstRet = logoUpdate.Body.Instructions.First(i => i.OpCode == OpCodes.Ret);
            var lil = logoUpdate.Body.GetILProcessor();
            lil.InsertBefore(firstRet, lil.Create(OpCodes.Ldarg_0));
            lil.InsertBefore(firstRet, lil.Create(OpCodes.Call, speedupLogo));

            // 1b. StandaloneStartScreen.Update(): present 3 VSync-paced frames of StandaloneStart (so the
            //     official "Slime Rancher" title logo is visibly flipped to TV & GamePad!), then replace
            //     throttled LoadSceneAsync("MainMenu") with uninterrupted synchronous FastSyncLoadMainMenu().
            var startScr = module.Types.Single(t => t.FullName == "StandaloneStartScreen");
            var startUpd = startScr.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var startFirst = startUpd.Body.Instructions[0];
            var sil = startUpd.Body.GetILProcessor();
            sil.InsertBefore(startFirst, sil.Create(OpCodes.Call, waitSplashFrame));
            sil.InsertBefore(startFirst, sil.Create(OpCodes.Brfalse_S, startFirst));
            sil.InsertBefore(startFirst, sil.Create(OpCodes.Ret));
            var startAsyncCall = startUpd.Body.Instructions.First(
                i => i.OpCode == OpCodes.Call && i.Operand is MethodReference r && r.Name == "LoadSceneAsync");
            startAsyncCall.Operand = fastSyncMainMenu;

            // 2. ObjectPool.CreatePool(GameObject, int, int): clamp initialPoolSize (0 in MainMenu, <=2 in world)
            var objPool = module.Types.Single(t => t.FullName == "ObjectPool");
            var createPool = objPool.Methods.Single(m => m.Name == "CreatePool" && !m.HasGenericParameters && m.Parameters.Count == 3 && m.Parameters[0].ParameterType.FullName == "UnityEngine.GameObject");
            var cpil = createPool.Body.GetILProcessor();
            var cpFirst = createPool.Body.Instructions[0];
            cpil.InsertBefore(cpFirst, cpil.Create(OpCodes.Ldarg_1));
            cpil.InsertBefore(cpFirst, cpil.Create(OpCodes.Call, clampPoolSize));
            cpil.InsertBefore(cpFirst, cpil.Create(OpCodes.Starg, createPool.Parameters[1]));

            // 3. OptionsV10..ctor(): set fresh-boot Wii U defaults (1280x720, Textures=HIGH, Shadows=NONE, Water=LOW)
            var optsV10 = module.Types.Single(t => t.FullName == "MonomiPark.SlimeRancher.Persist.OptionsV10");
            var optsCtor = optsV10.Methods.Single(m => m.IsConstructor && !m.IsStatic && !m.HasParameters);
            var optsRet = optsCtor.Body.Instructions[optsCtor.Body.Instructions.Count - 1];
            var oil = optsCtor.Body.GetILProcessor();
            oil.InsertBefore(optsRet, oil.Create(OpCodes.Ldarg_0));
            oil.InsertBefore(optsRet, oil.Create(OpCodes.Call, fixOptionsDefaults));

            // 4. SRQualitySettings.UpdateBaseQualityLevel(): guard redundant QualitySettings.SetQualityLevel calls
            //    + lock SetTextures/set_Textures permanently to masterTextureLimit=0 (prevents Wii U GX2 texture-reload crash!)
            var srQual = module.Types.Single(t => t.FullName == "SRQualitySettings");
            var updBase = srQual.Methods.Single(m => m.Name == "UpdateBaseQualityLevel" && !m.HasParameters);
            var setQualIns = updBase.Body.Instructions.First(i => i.Operand is MethodReference r && r.Name == "SetQualityLevel");
            var qil = updBase.Body.GetILProcessor();
            qil.InsertBefore(setQualIns, qil.Create(OpCodes.Pop)); // drop applyExpensiveChanges bool arg
            setQualIns.Operand = applySafeQuality;

            var lockTexLim = wiiuRt.Methods.Single(m => m.Name == "LockMasterTextureLimit");
            var lockPxLgt = wiiuRt.Methods.Single(m => m.Name == "LockPixelLightCount");
            var cfgConsoleOpts = wiiuRt.Methods.Single(m => m.Name == "ConfigureConsoleOptionsUI");
            var cfgConsolePause = wiiuRt.Methods.Single(m => m.Name == "ConfigureConsolePauseMenu");
            foreach (var tmName in new[] { "SetTextures", "set_Textures" })
            {
                var tm = srQual.Methods.FirstOrDefault(m => m.Name == tmName && m.HasBody);
                if (tm != null)
                {
                    tm.Body.ExceptionHandlers.Clear();
                    tm.Body.Variables.Clear();
                    tm.Body.Instructions.Clear();
                    var til = tm.Body.GetILProcessor();
                    til.Append(til.Create(OpCodes.Call, lockTexLim));
                    til.Append(til.Create(OpCodes.Ret));
                }
            }
            // Lock SetLighting / set_Lighting permanently to pixelLightCount=0 (sun + Important flashlight stay per-pixel;
            // 97 Desert + 42 Ranch point lights route to vertex/SH in ForwardBase -> 0 extra ForwardAdd passes!)
            foreach (var lmName in new[] { "SetLighting", "set_Lighting" })
            {
                var lm = srQual.Methods.FirstOrDefault(m => m.Name == lmName && m.HasBody);
                if (lm != null)
                {
                    lm.Body.ExceptionHandlers.Clear();
                    lm.Body.Variables.Clear();
                    lm.Body.Instructions.Clear();
                    var lil2 = lm.Body.GetILProcessor();
                    lil2.Append(lil2.Create(OpCodes.Call, lockPxLgt));
                    lil2.Append(lil2.Create(OpCodes.Ret));
                }
            }
            // Console-style OptionsUI: remove unsupported Video/Graphics & PC Keyboard tabs, skip SetupVideoSettings(),
            // redirect SelectVideoTab -> SelectAudioTab, and stub OnApplyResolution!
            var optUi = module.Types.Single(t => t.FullName == "OptionsUI");
            var optAwake = optUi.Methods.Single(m => m.Name == "Awake" && !m.HasParameters);
            var optRet = optAwake.Body.Instructions[optAwake.Body.Instructions.Count - 1];
            var oail = optAwake.Body.GetILProcessor();
            oail.InsertBefore(optRet, oail.Create(OpCodes.Ldarg_0));
            oail.InsertBefore(optRet, oail.Create(OpCodes.Call, cfgConsoleOpts));

            var selAudioTab = optUi.Methods.Single(m => m.Name == "SelectAudioTab" && !m.HasParameters);
            var selVideoTab = optUi.Methods.Single(m => m.Name == "SelectVideoTab" && !m.HasParameters);
            selVideoTab.Body.ExceptionHandlers.Clear();
            selVideoTab.Body.Variables.Clear();
            selVideoTab.Body.Instructions.Clear();
            var svtil = selVideoTab.Body.GetILProcessor();
            svtil.Append(svtil.Create(OpCodes.Ldarg_0));
            svtil.Append(svtil.Create(OpCodes.Call, selAudioTab));
            svtil.Append(svtil.Create(OpCodes.Ret));

            ClearMethodToRet(optUi.Methods.Single(m => m.Name == "SetupVideoSettings" && !m.HasParameters));
            ClearMethodToRet(optUi.Methods.Single(m => m.Name == "OnApplyResolution" && !m.HasParameters));
            // Console-style PauseMenu: hide Screenshot & Report a Bug buttons and rewire clean vertical navigation!
            var pmUi = module.Types.Single(t => t.FullName == "PauseMenu");
            var pmStart = pmUi.Methods.Single(m => m.Name == "Start" && !m.HasParameters);
            var pmRet = pmStart.Body.Instructions[pmStart.Body.Instructions.Count - 1];
            var pmIl = pmStart.Body.GetILProcessor();
            pmIl.InsertBefore(pmRet, pmIl.Create(OpCodes.Ldarg_0));
            pmIl.InsertBefore(pmRet, pmIl.Create(OpCodes.Call, cfgConsolePause));
            Console.WriteLine("Configured Console OptionsUI & PauseMenu (hidden Video/Keyboard/DisableGamepad/Screenshot/BugReport + RectMask2D)");

            // 5. ResourceBundle.LoadFromText(path, text): O(N) zero-Regex parser (100x faster!)
            var resBundle = module.Types.Single(t => t.FullName == "ResourceBundle");
            var loadFromText = resBundle.Methods.Single(m => m.Name == "LoadFromText" && m.Parameters.Count == 2);
            loadFromText.Body.ExceptionHandlers.Clear();
            loadFromText.Body.Variables.Clear();
            loadFromText.Body.Instructions.Clear();
            var rbil = loadFromText.Body.GetILProcessor();
            rbil.Append(rbil.Create(OpCodes.Ldarg_0));
            rbil.Append(rbil.Create(OpCodes.Ldarg_1));
            rbil.Append(rbil.Create(OpCodes.Call, fastLoadFromText));
            rbil.Append(rbil.Create(OpCodes.Ret));

            // 6. MessageDirector.SetCulture(CultureInfo, bool): compare CultureInfo.Name instead of reference equality
            var msgDir = module.Types.Single(t => t.FullName == "MessageDirector");
            var setCult = msgDir.Methods.Single(m => m.Name == "SetCulture" && m.Parameters.Count == 2 && m.Parameters[0].ParameterType.FullName == "System.Globalization.CultureInfo");
            var scInstrs = setCult.Body.Instructions;
            // IL_0000: ldarg.0; ldfld culture; ldarg.1; bne.un IL_000d
            var bneIns = scInstrs.First(i => i.OpCode == OpCodes.Bne_Un || i.OpCode == OpCodes.Bne_Un_S);
            var scil = setCult.Body.GetILProcessor();
            scil.InsertBefore(bneIns, scil.Create(OpCodes.Call, sameCulture));
            bneIns.OpCode = OpCodes.Brfalse;

            // 7. SECTR_AudioSystem.OnEnable(): clamp MaxInstances <= 64, LowpassInstances <= 12 (was 256 / 1024!)
            var sectrAudio = module.Types.Single(t => t.FullName == "SECTR_AudioSystem");
            var sectrOnEn = sectrAudio.Methods.Single(m => m.Name == "OnEnable" && !m.HasParameters);
            var sail = sectrOnEn.Body.GetILProcessor();
            var saFirst = sectrOnEn.Body.Instructions[0];
            sail.InsertBefore(saFirst, sail.Create(OpCodes.Ldarg_0));
            sail.InsertBefore(saFirst, sail.Create(OpCodes.Call, clampAudioSys));
            Console.WriteLine("Applied fast-boot patches (CompanyLogoScene, ObjectPool, OptionsV10, SRQualitySettings, ResourceBundle, MessageDirector, SECTR_AudioSystem)");

            // === UI & PER-FRAME GC / CPU FIXES ===
            // 1. LoadGameUI.Awake() -> OptimizeScrollMasks (Mask -> RectMask2D)
            var loadGameUi = module.Types.Single(t => t.FullName == "LoadGameUI");
            var lgAwake = loadGameUi.Methods.Single(m => m.Name == "Awake" && !m.HasParameters);
            var lgRet = lgAwake.Body.Instructions[lgAwake.Body.Instructions.Count - 1];
            var lgil = lgAwake.Body.GetILProcessor();
            lgil.InsertBefore(lgRet, lgil.Create(OpCodes.Ldarg_0));
            lgil.InsertBefore(lgRet, lgil.Create(OpCodes.Call, installOnLoadGame));

            // 2. SRStandaloneInputModule.ProcessMouseEvent(int): skip 93-Graphic RaycastAll unless touch/mouse active!
            var srSim = module.Types.Single(t => t.FullName == "SRStandaloneInputModule");
            var procMouse = srSim.Methods.Single(m => m.Name == "ProcessMouseEvent" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.Int32");
            var pmFirst = procMouse.Body.Instructions[0];
            var pmil = procMouse.Body.GetILProcessor();
            pmil.InsertBefore(pmFirst, pmil.Create(OpCodes.Call, shouldProcessMouse));
            pmil.InsertBefore(pmFirst, pmil.Create(OpCodes.Brtrue, pmFirst));
            pmil.InsertBefore(pmFirst, pmil.Create(OpCodes.Ret));

            // 3. SelectImageForAction.Update(): Start() already sets glyph; clear per-frame GC-allocating Update()!
            var selImg = module.Types.Single(t => t.FullName == "SelectImageForAction");
            ClearMethodToRet(selImg.Methods.Single(m => m.Name == "Update" && !m.HasParameters));

            // 4. LiquidSource.FixedUpdate(): fix dead-code branch & 100% zero-GC (early-out floating.Count == 0 BEFORE CountsAsUnderwater,
            //    reusable List<Rigidbody> via SnapshotFloatingKeys struct enumerator, zero KeyCollection/List allocs!)
            var liqSrc = module.Types.Single(t => t.FullName == "LiquidSource");
            var liqFixed = liqSrc.Methods.Single(m => m.Name == "FixedUpdate" && !m.HasParameters);
            var floatingFld = liqSrc.Fields.Single(f => f.Name == "floating");
            var liqCountsUw = liqSrc.Methods.Single(m => m.Name == "CountsAsUnderwater" && !m.HasParameters);
            var liqShouldRm = liqSrc.Methods.Single(m => m.Name == "ShouldRemoveBody" && m.Parameters.Count == 1);
            var liqUpdReact = liqSrc.Methods.Single(m => m.Name == "UpdateFloatingReactors" && m.Parameters.Count == 2);
            var liqBuoy = liqSrc.Methods.Single(m => m.Name == "Buoyancy" && m.Parameters.Count == 1);
            var dictCountRef = new MethodReference("get_Count", module.TypeSystem.Int32, floatingFld.FieldType) { HasThis = true };
            var dictRmRef = liqFixed.Body.Instructions.Select(i => i.Operand as MethodReference).First(r => r != null && r.Name == "Remove");
            var objNeqRef = liqFixed.Body.Instructions.Select(i => i.Operand as MethodReference).First(r => r != null && r.Name == "op_Inequality");
            var snapFloatingKeys = wiiuFast.Methods.Single(m => m.Name == "SnapshotFloatingKeys");
            var sharedVec3List = wiiuFast.Methods.Single(m => m.Name == "GetSharedVec3List");
            var rbListType = snapFloatingKeys.ReturnType;
            var rbListGetCount = new MethodReference("get_Count", module.TypeSystem.Int32, rbListType) { HasThis = true };
            var rbListGetItem = new MethodReference("get_Item", ((GenericInstanceType)rbListType).ElementType.GenericParameters[0], rbListType) { HasThis = true };
            rbListGetItem.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
            var rbTypeRef = ((GenericInstanceType)rbListType).GenericArguments[0];

            liqFixed.Body.ExceptionHandlers.Clear();
            liqFixed.Body.Variables.Clear();
            liqFixed.Body.Instructions.Clear();
            var vLiqKeys = new VariableDefinition(rbListType);
            var vLiqIdx = new VariableDefinition(module.TypeSystem.Int32);
            var vLiqCnt = new VariableDefinition(module.TypeSystem.Int32);
            var vLiqRb = new VariableDefinition(rbTypeRef);
            liqFixed.Body.Variables.Add(vLiqKeys);
            liqFixed.Body.Variables.Add(vLiqIdx);
            liqFixed.Body.Variables.Add(vLiqCnt);
            liqFixed.Body.Variables.Add(vLiqRb);
            liqFixed.Body.InitLocals = true;
            var lfil = liqFixed.Body.GetILProcessor();
            var lRet = lfil.Create(OpCodes.Ret);
            var lLoopBody = lfil.Create(OpCodes.Ldloc, vLiqKeys);
            var lLoopCond = lfil.Create(OpCodes.Ldloc, vLiqIdx);
            var lNext = lfil.Create(OpCodes.Ldloc, vLiqIdx);
            var lDoBuoy = lfil.Create(OpCodes.Ldarg_0);
            // if (floating == null || floating.Count == 0) return;
            lfil.Append(lfil.Create(OpCodes.Ldarg_0));
            lfil.Append(lfil.Create(OpCodes.Ldfld, floatingFld));
            lfil.Append(lfil.Create(OpCodes.Brfalse, lRet));
            lfil.Append(lfil.Create(OpCodes.Ldarg_0));
            lfil.Append(lfil.Create(OpCodes.Ldfld, floatingFld));
            lfil.Append(lfil.Create(OpCodes.Callvirt, dictCountRef));
            lfil.Append(lfil.Create(OpCodes.Brfalse, lRet));
            // if (!CountsAsUnderwater()) return;
            lfil.Append(lfil.Create(OpCodes.Ldarg_0));
            lfil.Append(lfil.Create(OpCodes.Call, liqCountsUw));
            lfil.Append(lfil.Create(OpCodes.Brfalse, lRet));
            // keys = SnapshotFloatingKeys(floating); if (keys == null) return;
            lfil.Append(lfil.Create(OpCodes.Ldarg_0));
            lfil.Append(lfil.Create(OpCodes.Ldfld, floatingFld));
            lfil.Append(lfil.Create(OpCodes.Call, snapFloatingKeys));
            lfil.Append(lfil.Create(OpCodes.Stloc, vLiqKeys));
            lfil.Append(lfil.Create(OpCodes.Ldloc, vLiqKeys));
            lfil.Append(lfil.Create(OpCodes.Brfalse, lRet));
            lfil.Append(lfil.Create(OpCodes.Ldloc, vLiqKeys));
            lfil.Append(lfil.Create(OpCodes.Callvirt, rbListGetCount));
            lfil.Append(lfil.Create(OpCodes.Stloc, vLiqCnt));
            lfil.Append(lfil.Create(OpCodes.Ldc_I4_0));
            lfil.Append(lfil.Create(OpCodes.Stloc, vLiqIdx));
            lfil.Append(lfil.Create(OpCodes.Br, lLoopCond));
            // loop body: rb = keys[i];
            lfil.Append(lLoopBody);
            lfil.Append(lfil.Create(OpCodes.Ldloc, vLiqIdx));
            lfil.Append(lfil.Create(OpCodes.Callvirt, rbListGetItem));
            lfil.Append(lfil.Create(OpCodes.Stloc, vLiqRb));
            lfil.Append(lfil.Create(OpCodes.Ldarg_0));
            lfil.Append(lfil.Create(OpCodes.Ldloc, vLiqRb));
            lfil.Append(lfil.Create(OpCodes.Call, liqShouldRm));
            lfil.Append(lfil.Create(OpCodes.Brfalse, lDoBuoy));
            // floating.Remove(rb); if (rb != null) UpdateFloatingReactors(rb, false);
            lfil.Append(lfil.Create(OpCodes.Ldarg_0));
            lfil.Append(lfil.Create(OpCodes.Ldfld, floatingFld));
            lfil.Append(lfil.Create(OpCodes.Ldloc, vLiqRb));
            lfil.Append(lfil.Create(OpCodes.Callvirt, dictRmRef));
            lfil.Append(lfil.Create(OpCodes.Pop));
            lfil.Append(lfil.Create(OpCodes.Ldloc, vLiqRb));
            lfil.Append(lfil.Create(OpCodes.Ldnull));
            lfil.Append(lfil.Create(OpCodes.Call, objNeqRef));
            lfil.Append(lfil.Create(OpCodes.Brfalse, lNext));
            lfil.Append(lfil.Create(OpCodes.Ldarg_0));
            lfil.Append(lfil.Create(OpCodes.Ldloc, vLiqRb));
            lfil.Append(lfil.Create(OpCodes.Ldc_I4_0));
            lfil.Append(lfil.Create(OpCodes.Call, liqUpdReact));
            lfil.Append(lfil.Create(OpCodes.Br, lNext));
            // else Buoyancy(rb);
            lfil.Append(lDoBuoy);
            lfil.Append(lfil.Create(OpCodes.Ldloc, vLiqRb));
            lfil.Append(lfil.Create(OpCodes.Call, liqBuoy));
            // i++;
            lfil.Append(lNext);
            lfil.Append(lfil.Create(OpCodes.Ldc_I4_1));
            lfil.Append(lfil.Create(OpCodes.Add));
            lfil.Append(lfil.Create(OpCodes.Stloc, vLiqIdx));
            // while (i < cnt)
            lfil.Append(lLoopCond);
            lfil.Append(lfil.Create(OpCodes.Ldloc, vLiqCnt));
            lfil.Append(lfil.Create(OpCodes.Blt, lLoopBody));
            lfil.Append(lRet);
            liqFixed.Body.MaxStackSize = 4;

            // 4b. LiquidSource.Buoyancy(): reuse static List<Vector3> (zero-GC buoyancy points!)
            var buoyNewVecList = liqBuoy.Body.Instructions.FirstOrDefault(
                i => i.OpCode == OpCodes.Newobj && i.Operand is MethodReference bmr && bmr.DeclaringType.FullName.Contains("List`1"));
            if (buoyNewVecList != null)
            {
                buoyNewVecList.OpCode = OpCodes.Call;
                buoyNewVecList.Operand = sharedVec3List;
            }

            // 5. Dirty-check SetActive in hot per-frame togglers (DeactivateBasedOnGadgetMode, EnableOnlyDuringTimeWindow,
            //    AmmoSlotUI, SpawnResource, WeaponVacuum) -> eliminates 70+ redundant native SetActive icalls & HUD dirties/frame!
            int safeActCnt = 0;
            foreach (var tname in new[] { "DeactivateBasedOnGadgetMode", "EnableOnlyDuringTimeWindow", "AmmoSlotUI", "SpawnResource", "WeaponVacuum" })
            {
                var ht = module.Types.FirstOrDefault(t => t.FullName == tname);
                var hm = ht?.Methods.FirstOrDefault(m => m.Name == "Update" && !m.HasParameters && m.HasBody);
                if (hm != null)
                {
                    foreach (var ins in hm.Body.Instructions)
                    {
                        if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) &&
                            ins.Operand is MethodReference mr &&
                            mr.DeclaringType != null && mr.DeclaringType.FullName == "UnityEngine.GameObject" &&
                            mr.Name == "SetActive" && mr.Parameters.Count == 1)
                        {
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = safeSetActive;
                            safeActCnt++;
                        }
                    }
                }
            }
            // 6. Throttle AmbianceDirector.UpdateZoneSetting() to 1/4 frames (only when currZoneSetting != null!)
            var ambDir = module.Types.FirstOrDefault(t => t.FullName == "AmbianceDirector");
            var updZone = ambDir?.Methods.FirstOrDefault(m => m.Name == "UpdateZoneSetting" && !m.HasParameters && m.HasBody);
            var currZoneFld = ambDir?.Fields.FirstOrDefault(f => f.Name == "currZoneSetting");
            if (updZone != null && currZoneFld != null)
            {
                var uzFirst = updZone.Body.Instructions[0];
                var uzil = updZone.Body.GetILProcessor();
                // if (currZoneSetting != null && !ShouldUpdateAmbianceZone()) return;
                uzil.InsertBefore(uzFirst, uzil.Create(OpCodes.Ldarg_0));
                uzil.InsertBefore(uzFirst, uzil.Create(OpCodes.Ldfld, currZoneFld));
                uzil.InsertBefore(uzFirst, uzil.Create(OpCodes.Brfalse, uzFirst));
                uzil.InsertBefore(uzFirst, uzil.Create(OpCodes.Call, shouldUpdAmb));
                uzil.InsertBefore(uzFirst, uzil.Create(OpCodes.Brtrue, uzFirst));
                uzil.InsertBefore(uzFirst, uzil.Create(OpCodes.Ret));
            }
            Console.WriteLine("Applied UI & GC fixes (LoadGameUI RectMask2D, SRStandaloneInputModule mouse skip, SelectImageForAction, LiquidSource.FixedUpdate, AmbianceZone throttle, SafeSetActive=" + safeActCnt + ")");

            // === v20 ESPRESSO CPU, PHYSICS & ZERO-ALLOC GC ACCELERATORS (100% GAMEPLAY/ANIM-IDENTICAL) ===
            // 1. RubberBoneEffect.LateUpdate() -> Pure Full-AOT scalar-float WiiUFastRuntime.BeginRubberSlime + StepRubberBone
            //    Eliminates 24-32 Unity C++ icalls/slime (MainMenu U: -20..45ms, Dry Reef U: -10..22ms!)
            var rbeType = module.Types.Single(t => t.FullName == "RubberBoneEffect");
            var rbeLate = rbeType.Methods.Single(m => m.Name == "LateUpdate" && !m.HasParameters);
            var vrType = rbeType.NestedTypes.Single(nt => nt.Name == "VertexRubber");
            var beType = rbeType.NestedTypes.Single(nt => nt.Name == "BoneEntry");
            var rbeStiff = rbeType.Fields.Single(f => f.Name == "stiffness");
            var rbeGrav = rbeType.Fields.Single(f => f.Name == "gravity");
            var rbeInvM = rbeType.Fields.Single(f => f.Name == "invMass");
            var vrBone = vrType.Fields.Single(f => f.Name == "bone");
            var vrRootPos = vrType.Fields.Single(f => f.Name == "rootPos");
            var vrPos = vrType.Fields.Single(f => f.Name == "pos");
            var vrVel = vrType.Fields.Single(f => f.Name == "vel");
            var vrInt = vrType.Fields.Single(f => f.Name == "intensity");
            var vrLastLoc = vrType.Fields.Single(f => f.Name == "lastLocalPos");
            var beTrans = beType.Fields.Single(f => f.Name == "trans");
            var compGetTf = rbeLate.Body.Instructions
                .Select(i => i.Operand as MethodReference)
                .First(r => r != null && r.Name == "get_transform");
            var rbeIl = rbeLate.Body.GetILProcessor();
            // Insert BeginRubberSlime right after `stloc.s 9` (timeAdjDamping) before loading `verts` loop!
            var powCall = rbeLate.Body.Instructions.First(i => i.Operand is MethodReference mr && mr.Name == "Pow");
            var stDamp = powCall.Next; // stloc.s 9
            var v7 = rbeLate.Body.Variables[7]; // heldFactor
            var v8 = rbeLate.Body.Variables[8]; // timeFactor
            var v9 = rbeLate.Body.Variables[9]; // timeAdjDamping
            var v10 = rbeLate.Body.Variables[10]; // VertexRubber loop item
            var beforeLoop = stDamp.Next;
            rbeIl.InsertBefore(beforeLoop, rbeIl.Create(OpCodes.Ldarg_0));
            rbeIl.InsertBefore(beforeLoop, rbeIl.Create(OpCodes.Call, compGetTf));
            rbeIl.InsertBefore(beforeLoop, rbeIl.Create(OpCodes.Ldloc, v8));
            rbeIl.InsertBefore(beforeLoop, rbeIl.Create(OpCodes.Ldloc, v9));
            rbeIl.InsertBefore(beforeLoop, rbeIl.Create(OpCodes.Ldarg_0));
            rbeIl.InsertBefore(beforeLoop, rbeIl.Create(OpCodes.Ldfld, rbeStiff));
            rbeIl.InsertBefore(beforeLoop, rbeIl.Create(OpCodes.Ldarg_0));
            rbeIl.InsertBefore(beforeLoop, rbeIl.Create(OpCodes.Ldfld, rbeGrav));
            rbeIl.InsertBefore(beforeLoop, rbeIl.Create(OpCodes.Ldarg_0));
            rbeIl.InsertBefore(beforeLoop, rbeIl.Create(OpCodes.Ldfld, rbeInvM));
            rbeIl.InsertBefore(beforeLoop, rbeIl.Create(OpCodes.Ldloc, v7));
            rbeIl.InsertBefore(beforeLoop, rbeIl.Create(OpCodes.Call, beginRubber));
            // Replace `ldloc.s 10; ldloc.s 8; ldloc.s 9; ldloc.s 7; callvirt VertexRubber::LateUpdate`
            var vrCall = rbeLate.Body.Instructions.First(i => i.Operand is MethodReference mr && mr.Name == "LateUpdate" && mr.DeclaringType.Name == "VertexRubber");
            var ld10 = vrCall.Previous.Previous.Previous.Previous;
            rbeIl.Remove(vrCall.Previous.Previous.Previous); // ldloc.s 8
            rbeIl.Remove(vrCall.Previous.Previous);          // ldloc.s 9
            rbeIl.Remove(vrCall.Previous);                   // ldloc.s 7
            rbeIl.InsertBefore(vrCall, rbeIl.Create(OpCodes.Ldfld, vrBone));
            rbeIl.InsertBefore(vrCall, rbeIl.Create(OpCodes.Ldfld, beTrans));
            rbeIl.InsertBefore(vrCall, rbeIl.Create(OpCodes.Ldloc, v10));
            rbeIl.InsertBefore(vrCall, rbeIl.Create(OpCodes.Ldflda, vrRootPos));
            rbeIl.InsertBefore(vrCall, rbeIl.Create(OpCodes.Ldloc, v10));
            rbeIl.InsertBefore(vrCall, rbeIl.Create(OpCodes.Ldflda, vrPos));
            rbeIl.InsertBefore(vrCall, rbeIl.Create(OpCodes.Ldloc, v10));
            rbeIl.InsertBefore(vrCall, rbeIl.Create(OpCodes.Ldflda, vrVel));
            rbeIl.InsertBefore(vrCall, rbeIl.Create(OpCodes.Ldloc, v10));
            rbeIl.InsertBefore(vrCall, rbeIl.Create(OpCodes.Ldfld, vrInt));
            rbeIl.InsertBefore(vrCall, rbeIl.Create(OpCodes.Ldloc, v10));
            rbeIl.InsertBefore(vrCall, rbeIl.Create(OpCodes.Ldflda, vrLastLoc));
            vrCall.OpCode = OpCodes.Call;
            vrCall.Operand = stepRubber;
            if (rbeLate.Body.MaxStackSize < 8) rbeLate.Body.MaxStackSize = 8;

            // 2. Zero-alloc PhysicsUtil.RadiusOfObject(GameObject)
            var physUtil = module.Types.Single(t => t.FullName == "PhysicsUtil");
            var radObj = physUtil.Methods.Single(m => m.Name == "RadiusOfObject" && m.Parameters.Count == 1);
            radObj.Body.ExceptionHandlers.Clear();
            radObj.Body.Variables.Clear();
            radObj.Body.Instructions.Clear();
            var roil = radObj.Body.GetILProcessor();
            roil.Append(roil.Create(OpCodes.Ldarg_0));
            roil.Append(roil.Create(OpCodes.Call, fastRadius));
            roil.Append(roil.Create(OpCodes.Ret));

            // 3. Zero-alloc SRBehaviour.PlayFX(GameObject)
            var srBeh = module.Types.Single(t => t.FullName == "SRBehaviour");
            var playFx = srBeh.Methods.Single(m => m.Name == "PlayFX" && m.Parameters.Count == 1);
            playFx.Body.ExceptionHandlers.Clear();
            playFx.Body.Variables.Clear();
            playFx.Body.Instructions.Clear();
            var pfil = playFx.Body.GetILProcessor();
            pfil.Append(pfil.Create(OpCodes.Ldarg_0));
            pfil.Append(pfil.Create(OpCodes.Call, fastPlayFx));
            pfil.Append(pfil.Create(OpCodes.Ret));

            // 4. Zero-alloc CellDirector.Get overloads + GetNonignoredAnimalCount (kills LINQ Select & KeyCollection boxing!)
            var cellDir = module.Types.Single(t => t.FullName == "CellDirector");
            var cdIdxFld = cellDir.Fields.Single(f => f.Name == "identifiableIndex");
            var cdIgnFld = cellDir.Fields.Single(f => f.Name == "ignoreCoopCorralAnimals");
            var cdGetById = cellDir.Methods.Single(m => m.Name == "Get" && !m.IsStatic && m.Parameters.Count == 2 && m.Parameters[0].ParameterType.FullName == "Identifiable/Id");
            cdGetById.Body.ExceptionHandlers.Clear();
            cdGetById.Body.Variables.Clear();
            cdGetById.Body.Instructions.Clear();
            var cd1 = cdGetById.Body.GetILProcessor();
            cd1.Append(cd1.Create(OpCodes.Ldarg_0));
            cd1.Append(cd1.Create(OpCodes.Ldfld, cdIdxFld));
            cd1.Append(cd1.Create(OpCodes.Ldarg_1));
            cd1.Append(cd1.Create(OpCodes.Ldarg_2));
            cd1.Append(cd1.Create(OpCodes.Call, fastCellGetId));
            cd1.Append(cd1.Create(OpCodes.Ret));

            var cdGetByIds = cellDir.Methods.Single(m => m.Name == "Get" && !m.IsStatic && m.Parameters.Count == 3 && m.Parameters[0].ParameterType.FullName.StartsWith("System.Collections.Generic.IEnumerable`1"));
            cdGetByIds.Body.ExceptionHandlers.Clear();
            cdGetByIds.Body.Variables.Clear();
            cdGetByIds.Body.Instructions.Clear();
            var cd2 = cdGetByIds.Body.GetILProcessor();
            cd2.Append(cd2.Create(OpCodes.Ldarg_0));
            cd2.Append(cd2.Create(OpCodes.Ldfld, cdIdxFld));
            cd2.Append(cd2.Create(OpCodes.Ldarg_1));
            cd2.Append(cd2.Create(OpCodes.Ldarg_2));
            cd2.Append(cd2.Create(OpCodes.Ldarg_3));
            cd2.Append(cd2.Create(OpCodes.Call, fastCellGetIds));
            cd2.Append(cd2.Create(OpCodes.Ret));

            var cdNonIgn = cellDir.Methods.Single(m => m.Name == "GetNonignoredAnimalCount" && !m.HasParameters);
            cdNonIgn.Body.ExceptionHandlers.Clear();
            cdNonIgn.Body.Variables.Clear();
            cdNonIgn.Body.Instructions.Clear();
            var cd3 = cdNonIgn.Body.GetILProcessor();
            cd3.Append(cd3.Create(OpCodes.Ldarg_0));
            cd3.Append(cd3.Create(OpCodes.Ldfld, cdIdxFld));
            cd3.Append(cd3.Create(OpCodes.Ldarg_0));
            cd3.Append(cd3.Create(OpCodes.Ldfld, cdIgnFld));
            cd3.Append(cd3.Create(OpCodes.Call, fastNonIgnAnim));
            cd3.Append(cd3.Create(OpCodes.Ret));

            // 5. FindConsumable.FindNearestConsumable: eliminate redundant 2nd Dictionary lookup (reuse TryGetValue local V_7!)
            var findCons = module.Types.Single(t => t.FullName == "FindConsumable");
            var findNear = findCons.Methods.Single(m => m.Name == "FindNearestConsumable" && m.Parameters.Count == 2);
            var getItemCall = findNear.Body.Instructions.FirstOrDefault(
                i => i.Operand is MethodReference mr && mr.Name == "get_Item" && mr.DeclaringType.FullName.StartsWith("System.Collections.Generic.Dictionary`2"));
            if (getItemCall != null)
            {
                // Replace `ldarg.0; ldfld searchIds; ldloca.s 5; call get_Id; callvirt Dictionary.get_Item` with `ldloc.s 7`
                var fcIl = findNear.Body.GetILProcessor();
                var p1 = getItemCall.Previous;                 // call get_Id
                var p2 = p1.Previous;                          // ldloca.s 5
                var p3 = p2.Previous;                          // ldfld searchIds
                var p4 = p3.Previous;                          // ldarg.0
                fcIl.Replace(p4, fcIl.Create(OpCodes.Ldloc, findNear.Body.Variables[7]));
                fcIl.Remove(p3);
                fcIl.Remove(p2);
                fcIl.Remove(p1);
                fcIl.Remove(getItemCall);
            }

            // 6. Zero-alloc TrackCollisions.CurrColliders()
            var tcType = module.Types.Single(t => t.FullName == "TrackCollisions");
            var tcCurr = tcType.Methods.Single(m => m.Name == "CurrColliders" && !m.HasParameters);
            var tcDict = tcType.Fields.Single(f => f.Name == "currColliders");
            var tcSet = tcType.Fields.Single(f => f.Name == "gameObjSet");
            tcCurr.Body.ExceptionHandlers.Clear();
            tcCurr.Body.Variables.Clear();
            tcCurr.Body.Instructions.Clear();
            var tcil = tcCurr.Body.GetILProcessor();
            tcil.Append(tcil.Create(OpCodes.Ldarg_0));
            tcil.Append(tcil.Create(OpCodes.Ldfld, tcDict));
            tcil.Append(tcil.Create(OpCodes.Ldarg_0));
            tcil.Append(tcil.Create(OpCodes.Ldfld, tcSet));
            tcil.Append(tcil.Create(OpCodes.Call, fastTrackClean));
            tcil.Append(tcil.Create(OpCodes.Ret));

            // 7. Cache SlimeSubbehaviourPlexer.distToGround (cuts 94% of Collider.get_bounds() icalls in FixedUpdate!)
            var plexer = module.Types.Single(t => t.FullName == "SlimeSubbehaviourPlexer");
            var plexFix = plexer.Methods.Single(m => m.Name == "RegistryFixedUpdate" && !m.HasParameters);
            var distFld = plexer.Fields.Single(f => f.Name == "distToGround");
            var stDist = plexFix.Body.Instructions.First(i => i.OpCode == OpCodes.Stfld && i.Operand == distFld);
            var afterDist = stDist.Next; // IL_0038: call Time::get_fixedTime()
            var pfFirst = plexFix.Body.Instructions[0];
            var pfxIl = plexFix.Body.GetILProcessor();
            pfxIl.InsertBefore(pfFirst, pfxIl.Create(OpCodes.Ldarg_0));
            pfxIl.InsertBefore(pfFirst, pfxIl.Create(OpCodes.Ldfld, distFld));
            pfxIl.InsertBefore(pfFirst, pfxIl.Create(OpCodes.Call, shouldRefreshDist));
            pfxIl.InsertBefore(pfFirst, pfxIl.Create(OpCodes.Brfalse, afterDist));

            // 8. ActorRegistry.{Update,FixedUpdate,LateUpdate}: strip per-element try/catch LMF overhead + clear only `count` slots!
            var actorReg = module.Types.Single(t => t.FullName == "ActorRegistry");
            int arPatched = 0;
            foreach (var arName in new[] { "Update", "FixedUpdate", "LateUpdate" })
            {
                var arm = actorReg.Methods.FirstOrDefault(m => m.Name == arName && !m.HasParameters && m.HasBody);
                if (arm == null || arm.Body.ExceptionHandlers.Count == 0) continue;
                var eh0 = arm.Body.ExceptionHandlers[0];
                var tryStart = eh0.TryStart;
                var callVirt = tryStart.Next; // callvirt Registry*Update()
                var afterCatch = arm.Body.ExceptionHandlers[arm.Body.ExceptionHandlers.Count - 1].HandlerEnd; // IL_011b: ldloc.1
                var arIl = arm.Body.GetILProcessor();
                arm.Body.ExceptionHandlers.Clear();
                // Insert null-check `ldloc.2; brfalse afterCatch` before tryStart (`ldloc.2; callvirt Registry*`)
                arIl.InsertBefore(tryStart, arIl.Create(OpCodes.Ldloc_2));
                arIl.InsertBefore(tryStart, arIl.Create(OpCodes.Brfalse, afterCatch));
                // Delete everything from callVirt.Next (`leave IL_011b` + catch handlers) up to afterCatch
                var cur = callVirt.Next;
                while (cur != null && cur != afterCatch)
                {
                    var nxt = cur.Next;
                    arIl.Remove(cur);
                    cur = nxt;
                }
                // Also optimize trailing Array.Clear(buf, 0, buf.Length) -> Array.Clear(buf, 0, count /*V_0*/)
                var clearCall = arm.Body.Instructions.LastOrDefault(i => i.Operand is MethodReference mr && mr.Name == "Clear");
                if (clearCall != null && clearCall.Previous.OpCode == OpCodes.Conv_I4 && clearCall.Previous.Previous.OpCode == OpCodes.Ldlen)
                {
                    var convI4 = clearCall.Previous;
                    var ldlen = convI4.Previous;
                    var ldfldBuf = ldlen.Previous;
                    var ldarg0 = ldfldBuf.Previous;
                    arIl.Replace(ldarg0, arIl.Create(OpCodes.Ldloc_0));
                    arIl.Remove(ldfldBuf);
                    arIl.Remove(ldlen);
                    arIl.Remove(convI4);
                }
                arPatched++;
            }

            // 9. Detach ALL camera RenderTextures before EVERY SceneManager.LoadScene / LoadSceneAsync call!
            int loadSceneDetaches = 0;
            foreach (var t in AllTypes(module.Types))
            {
                if (t == wiiuRt) continue;
                foreach (var m in t.Methods)
                {
                    if (!m.HasBody) continue;
                    var mil = m.Body.GetILProcessor();
                    foreach (var ins in m.Body.Instructions.ToArray())
                    {
                        if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference mr &&
                            mr.DeclaringType != null && mr.DeclaringType.FullName == "UnityEngine.SceneManagement.SceneManager" &&
                            (mr.Name == "LoadScene" || mr.Name == "LoadSceneAsync"))
                        {
                            mil.InsertBefore(ins, mil.Create(OpCodes.Call, detachCams));
                            loadSceneDetaches++;
                        }
                    }
                }
            }
            Console.WriteLine("Applied v20 CPU/GC/Physics accelerators (RubberBoneEffect scalar-AOT, RadiusOfObject, PlayFX, CellDirector x3, FindConsumable, TrackCollisions, Plexer distToGround, ActorRegistry=" + arPatched + ", LoadSceneDetach=" + loadSceneDetaches + ")");

            // === v20 FINAL ZERO-ALLOC GC ANNIHILATION & ESPRESSO CPU PASS (PROVEN BY LIVE PROFILER) ===
            // 10. Zero-alloc ControllerCollisionForwarder.OnControllerColliderHit (eliminates +1,592 KB/5s Component[]!)
            var ccfType = module.Types.Single(t => t.FullName == "ControllerCollisionForwarder");
            var ccfHit = ccfType.Methods.Single(m => m.Name == "OnControllerColliderHit" && m.Parameters.Count == 1);
            ccfHit.Body.ExceptionHandlers.Clear();
            ccfHit.Body.Variables.Clear();
            ccfHit.Body.Instructions.Clear();
            var ccfil = ccfHit.Body.GetILProcessor();
            ccfil.Append(ccfil.Create(OpCodes.Ldarg_0));
            ccfil.Append(ccfil.Create(OpCodes.Ldarg_1));
            ccfil.Append(ccfil.Create(OpCodes.Call, fwdCtrlHit));
            ccfil.Append(ccfil.Create(OpCodes.Ret));

            // 11. Zero-alloc FindConsumable.FindNearestConsumable(out float) (eliminates +1,416 KB/5s Mono 2.x Dictionary.Keys!)
            var findNear1 = findCons.Methods.Single(m => m.Name == "FindNearestConsumable" && m.Parameters.Count == 1);
            var fn1Il = findNear1.Body.GetILProcessor();
            var fn1GetKeys = findNear1.Body.Instructions.First(i => i.Operand is MethodReference mr && mr.Name == "get_Keys");
            var fn1AsEnum = findNear1.Body.Instructions.First(i => i.Operand is MethodReference mr && mr.Name == "AsEnumerable");
            var fn1CdGet = findNear1.Body.Instructions.First(i => i.Operand is MethodReference mr && mr.DeclaringType.FullName == "CellDirector" && mr.Name == "Get");
            fn1Il.Remove(fn1GetKeys);
            fn1Il.Remove(fn1AsEnum);
            fn1CdGet.OpCode = OpCodes.Call;
            fn1CdGet.Operand = cellGetByDict;

            // 12. Zero-alloc PhaseSiteDirector.Update + PickRandomAvailableSite (eliminates +1,208 KB/5s!)
            var psdType = module.Types.Single(t => t.FullName == "PhaseSiteDirector");
            var psdUpd = psdType.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var psdNewList = psdUpd.Body.Instructions.First(i => i.OpCode == OpCodes.Newobj);
            psdNewList.OpCode = OpCodes.Call;
            psdNewList.Operand = copyPhaseSites;
            var psdPick = psdType.Methods.Single(m => m.Name == "PickRandomAvailableSite" && !m.HasParameters);
            var psdElemAt = psdPick.Body.Instructions.First(i => i.Operand is MethodReference mr && mr.Name == "ElementAt");
            psdElemAt.OpCode = OpCodes.Call;
            psdElemAt.Operand = pickPhaseSiteAt;

            // 13. Zero-alloc CellDirector.Update + DirectedActorSpawner.CanSpawn (eliminates +662 KB/5s!)
            var cdUpd = cellDir.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            int cdOptCnt = 0;
            foreach (var ins in cdUpd.Body.Instructions.ToArray())
            {
                if (ins.OpCode == OpCodes.Newobj && ins.Operand is MethodReference mr)
                {
                    if (mr.DeclaringType.FullName.Contains("Dictionary`2") && mr.DeclaringType.FullName.Contains("DirectedSlimeSpawner"))
                    {
                        ins.OpCode = OpCodes.Call; ins.Operand = sharedSlimeWeights; cdOptCnt++;
                    }
                    else if (mr.DeclaringType.FullName.Contains("List`1") && mr.DeclaringType.FullName.Contains("DirectedAnimalSpawner"))
                    {
                        ins.OpCode = OpCodes.Call; ins.Operand = sharedAnimSpawners; cdOptCnt++;
                    }
                }
                else if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) && ins.Operand is MethodReference cmr)
                {
                    if (cmr.Name == "Pick" && cmr.DeclaringType.FullName == "Randoms" && cmr is GenericInstanceMethod gim)
                    {
                        var ga = gim.GenericArguments[0].FullName;
                        if (ga == "DirectedSlimeSpawner") { ins.OpCode = OpCodes.Call; ins.Operand = pickSlimeSpawner; cdOptCnt++; }
                        else if (ga == "DirectedAnimalSpawner") { ins.OpCode = OpCodes.Call; ins.Operand = pickAnimSpawner; cdOptCnt++; }
                    }
                    else if (cmr.Name == "Count" && cmr.DeclaringType.FullName == "System.Linq.Enumerable")
                    {
                        ins.OpCode = OpCodes.Call; ins.Operand = entryCount; cdOptCnt++;
                    }
                }
            }
            var dasType = module.Types.Single(t => t.FullName == "DirectedActorSpawner");
            var dasCan = dasType.Methods.Single(m => m.Name == "CanSpawn" && m.Parameters.Count == 1);
            var dasReg = dasType.Fields.Single(f => f.Name == "region");
            var dasCon = dasType.Fields.Single(f => f.Name == "constraints");
            var dasTd = dasType.Fields.Single(f => f.Name == "timeDir");
            dasCan.Body.ExceptionHandlers.Clear();
            dasCan.Body.Variables.Clear();
            dasCan.Body.Instructions.Clear();
            var dacil = dasCan.Body.GetILProcessor();
            dacil.Append(dacil.Create(OpCodes.Ldarg_0)); dacil.Append(dacil.Create(OpCodes.Ldfld, dasReg));
            dacil.Append(dacil.Create(OpCodes.Ldarg_0)); dacil.Append(dacil.Create(OpCodes.Ldfld, dasCon));
            dacil.Append(dacil.Create(OpCodes.Ldarg_0)); dacil.Append(dacil.Create(OpCodes.Ldfld, dasTd));
            dacil.Append(dacil.Create(OpCodes.Ldarg_1));
            dacil.Append(dacil.Create(OpCodes.Call, canSpawnerSpawn));
            dacil.Append(dacil.Create(OpCodes.Ret));

            // 14. Zero-alloc TrackContainedIdentifiables.LateUpdate (eliminates +248 KB/5s 4x LINQ + ToDictionary!)
            var tciType = module.Types.Single(t => t.FullName == "TrackContainedIdentifiables");
            var tciLate = tciType.Methods.Single(m => m.Name == "LateUpdate" && !m.HasParameters);
            var tciMeta = tciType.Fields.Single(f => f.Name == "metadataDict");
            var tciRem = tciType.Fields.Single(f => f.Name == "wasRemoved");
            tciLate.Body.ExceptionHandlers.Clear();
            tciLate.Body.Variables.Clear();
            tciLate.Body.Instructions.Clear();
            var tciil = tciLate.Body.GetILProcessor();
            tciil.Append(tciil.Create(OpCodes.Ldarg_0)); tciil.Append(tciil.Create(OpCodes.Ldfld, tciMeta));
            tciil.Append(tciil.Create(OpCodes.Ldarg_0)); tciil.Append(tciil.Create(OpCodes.Ldfld, tciRem));
            tciil.Append(tciil.Create(OpCodes.Call, clearTrackInt));
            tciil.Append(tciil.Create(OpCodes.Ret));

            // 15. Zero-alloc GadgetDirector.Update + WeaponVacuum.Consume reusable lists (eliminates +376 KB/5s!)
            var gdType = module.Types.Single(t => t.FullName == "GadgetDirector");
            var gdUpd = gdType.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var gdNewList = gdUpd.Body.Instructions.First(i => i.OpCode == OpCodes.Newobj && i.Operand is MethodReference mr && mr.DeclaringType.FullName.Contains("List`1"));
            gdNewList.OpCode = OpCodes.Call;
            gdNewList.Operand = sharedGadgetRem;

            var wvType = module.Types.Single(t => t.FullName == "WeaponVacuum");
            var wvCons = wvType.Methods.Single(m => m.Name == "Consume" && m.Parameters.Count == 1);
            var wvNewList = wvCons.Body.Instructions.First(i => i.OpCode == OpCodes.Newobj && i.Operand is MethodReference mr && mr.DeclaringType.FullName.Contains("List`1"));
            wvNewList.OpCode = OpCodes.Call;
            wvNewList.Operand = sharedLiquidBuf;

            // 16. Dirty-checked PropertyToID VacColorAnimator.Update (eliminates 4 native string hashes/f + uniform uploads!)
            var vcaType = module.Types.Single(t => t.FullName == "VacColorAnimator");
            var vcaUpd = vcaType.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var vcaSpiral = vcaType.Fields.Single(f => f.Name == "vacSpiralMat");
            var vcaDial = vcaType.Fields.Single(f => f.Name == "vacDialMat");
            var vcaColVal = vcaType.Fields.Single(f => f.Name == "colorVal");
            var vcaFirstSet = vcaUpd.Body.Instructions.First(i => i.OpCode == OpCodes.Ldfld && i.Operand == vcaSpiral);
            var vcaStart = vcaFirstSet.Previous; // IL_00ef: ldarg.0 (branch target!)
            var vcaRet = vcaUpd.Body.Instructions[vcaUpd.Body.Instructions.Count - 1];
            var vcail = vcaUpd.Body.GetILProcessor();
            var vcur = vcaStart.Next;
            while (vcur != null && vcur != vcaRet)
            {
                var nxt = vcur.Next;
                vcail.Remove(vcur);
                vcur = nxt;
            }
            vcail.InsertBefore(vcaRet, vcail.Create(OpCodes.Ldfld, vcaSpiral));
            vcail.InsertBefore(vcaRet, vcail.Create(OpCodes.Ldarg_0));
            vcail.InsertBefore(vcaRet, vcail.Create(OpCodes.Ldfld, vcaDial));
            vcail.InsertBefore(vcaRet, vcail.Create(OpCodes.Ldarg_0));
            vcail.InsertBefore(vcaRet, vcail.Create(OpCodes.Ldfld, vcaColVal));
            vcail.InsertBefore(vcaRet, vcail.Create(OpCodes.Ldloc_1));
            vcail.InsertBefore(vcaRet, vcail.Create(OpCodes.Ldloc_2));
            vcail.InsertBefore(vcaRet, vcail.Create(OpCodes.Call, applyVacCols));

            // 17. Zero-alloc ProgressDirector.Update() (eliminates Mono 2.x Dictionary.Values ValueCollection alloc EVERY FRAME!)
            var pdType = module.Types.Single(t => t.FullName == "ProgressDirector");
            var pdUpd = pdType.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var pdDictFld = pdType.Fields.Single(f => f.Name == "delayedProgressDict");
            var pdDictGit = (GenericInstanceType)pdDictFld.FieldType;
            var pdDictDef = pdDictGit.Resolve();
            var pdEnumDef = pdDictDef.NestedTypes.Single(nt => nt.Name == "Enumerator");
            var pdEnumRef = module.ImportReference(pdEnumDef);
            var pdEnumGit = new GenericInstanceType(pdEnumRef);
            pdEnumGit.GenericArguments.Add(pdDictGit.GenericArguments[0]);
            pdEnumGit.GenericArguments.Add(pdDictGit.GenericArguments[1]);
            // Open generic return types (!0, !1) as required by ECMA-335 & Mono Full-AOT!
            var pdEnumOpen = new GenericInstanceType(pdEnumRef);
            pdEnumOpen.GenericArguments.Add(pdDictDef.GenericParameters[0]);
            pdEnumOpen.GenericArguments.Add(pdDictDef.GenericParameters[1]);
            var pdGetEnumRef = new MethodReference("GetEnumerator", pdEnumOpen, pdDictGit) { HasThis = true };
            var pdKvpDef = module.ImportReference(typeof(KeyValuePair<,>)).Resolve();
            var pdKvpRef = module.ImportReference(pdKvpDef);
            var pdKvpGit = new GenericInstanceType(pdKvpRef);
            pdKvpGit.GenericArguments.Add(pdDictGit.GenericArguments[0]);
            pdKvpGit.GenericArguments.Add(pdDictGit.GenericArguments[1]);
            var pdKvpOpen = new GenericInstanceType(pdKvpRef);
            pdKvpOpen.GenericArguments.Add(pdEnumDef.GenericParameters[0]);
            pdKvpOpen.GenericArguments.Add(pdEnumDef.GenericParameters[1]);
            var pdMoveNextRef = new MethodReference("MoveNext", module.TypeSystem.Boolean, pdEnumGit) { HasThis = true };
            var pdGetCurRef = new MethodReference("get_Current", pdKvpOpen, pdEnumGit) { HasThis = true };
            var pdDisposeRef = new MethodReference("Dispose", module.TypeSystem.Void, pdEnumGit) { HasThis = true };
            var pdKvpValRef = new MethodReference("get_Value", pdKvpDef.GenericParameters[1], pdKvpGit) { HasThis = true };
            var pdTrackerUpd = pdDictGit.GenericArguments[1].Resolve().Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            pdUpd.Body.ExceptionHandlers.Clear();
            pdUpd.Body.Variables.Clear();
            pdUpd.Body.Instructions.Clear();
            pdUpd.Body.InitLocals = true;
            var vEnum = new VariableDefinition(pdEnumGit);
            var vKvp = new VariableDefinition(pdKvpGit);
            pdUpd.Body.Variables.Add(vEnum);
            pdUpd.Body.Variables.Add(vKvp);
            var pdil = pdUpd.Body.GetILProcessor();
            var pdCheck = pdil.Create(OpCodes.Ldloca, vEnum);
            var pdLoop = pdil.Create(OpCodes.Ldloca, vEnum);
            pdil.Append(pdil.Create(OpCodes.Ldarg_0));
            pdil.Append(pdil.Create(OpCodes.Ldfld, pdDictFld));
            pdil.Append(pdil.Create(OpCodes.Callvirt, pdGetEnumRef));
            pdil.Append(pdil.Create(OpCodes.Stloc, vEnum));
            pdil.Append(pdil.Create(OpCodes.Br, pdCheck));
            pdil.Append(pdLoop);
            pdil.Append(pdil.Create(OpCodes.Call, pdGetCurRef));
            pdil.Append(pdil.Create(OpCodes.Stloc, vKvp));
            pdil.Append(pdil.Create(OpCodes.Ldloca, vKvp));
            pdil.Append(pdil.Create(OpCodes.Call, pdKvpValRef));
            pdil.Append(pdil.Create(OpCodes.Callvirt, pdTrackerUpd));
            pdil.Append(pdCheck);
            pdil.Append(pdil.Create(OpCodes.Call, pdMoveNextRef));
            pdil.Append(pdil.Create(OpCodes.Brtrue, pdLoop));
            pdil.Append(pdil.Create(OpCodes.Ldloca, vEnum));
            pdil.Append(pdil.Create(OpCodes.Call, pdDisposeRef));
            pdil.Append(pdil.Create(OpCodes.Ret));
            pdUpd.Body.MaxStackSize = 3;

            // 18. DynamicBone: 30 Hz smooth Verlet substeps (matches 30 FPS display -> -33% U1/U2!)
            var dbType = module.Types.Single(t => t.FullName == "DynamicBone");
            var dbRateFld = dbType.Fields.Single(f => f.Name == "m_UpdateRate");
            var dbStart = dbType.Methods.Single(m => m.Name == "Start" && !m.HasParameters);
            var dbIl = dbStart.Body.GetILProcessor();
            var dbFirst = dbStart.Body.Instructions[0];
            dbIl.InsertBefore(dbFirst, dbIl.Create(OpCodes.Ldarg_0));
            dbIl.InsertBefore(dbFirst, dbIl.Create(OpCodes.Ldc_R4, 30f));
            dbIl.InsertBefore(dbFirst, dbIl.Create(OpCodes.Stfld, dbRateFld));

            // 19. AmbianceDirector.Update(): run slow day/night sky/light interpolation at 15 Hz (instant underwater!)
            var ambUpd = ambDir.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var ambWater = ambDir.Fields.Single(f => f.Name == "waterCount");
            var ambSea = ambDir.Fields.Single(f => f.Name == "seaCount");
            var ambFirst = ambUpd.Body.Instructions[0];
            var ambil = ambUpd.Body.GetILProcessor();
            ambil.InsertBefore(ambFirst, ambil.Create(OpCodes.Ldarg_0));
            ambil.InsertBefore(ambFirst, ambil.Create(OpCodes.Ldfld, ambWater));
            ambil.InsertBefore(ambFirst, ambil.Create(OpCodes.Ldarg_0));
            ambil.InsertBefore(ambFirst, ambil.Create(OpCodes.Ldfld, ambSea));
            ambil.InsertBefore(ambFirst, ambil.Create(OpCodes.Ldarg_0));
            ambil.InsertBefore(ambFirst, ambil.Create(OpCodes.Ldfld, currZoneFld));
            ambil.InsertBefore(ambFirst, ambil.Create(OpCodes.Call, shouldRunSlowAmb));
            ambil.InsertBefore(ambFirst, ambil.Create(OpCodes.Brtrue, ambFirst));
            ambil.InsertBefore(ambFirst, ambil.Create(OpCodes.Ret));

            // 20. Replace TweenUtil.ScaleIn/ScaleOut/ScaleTo -> WiiUFastTween (eliminates 22+ iTween.FixedUpdate + Hashtable GC!)
            var tweenUtil = module.Types.Single(t => t.FullName == "TweenUtil");
            var tuScaleIn = tweenUtil.Methods.Single(m => m.Name == "ScaleIn" && m.Parameters.Count == 3);
            tuScaleIn.Body.ExceptionHandlers.Clear(); tuScaleIn.Body.Variables.Clear(); tuScaleIn.Body.Instructions.Clear();
            var tsiIl = tuScaleIn.Body.GetILProcessor();
            tsiIl.Append(tsiIl.Create(OpCodes.Ldarg_0)); tsiIl.Append(tsiIl.Create(OpCodes.Ldarg_1)); tsiIl.Append(tsiIl.Create(OpCodes.Ldarg_2));
            tsiIl.Append(tsiIl.Create(OpCodes.Call, fastScaleIn)); tsiIl.Append(tsiIl.Create(OpCodes.Ret));

            var tuScaleOut = tweenUtil.Methods.Single(m => m.Name == "ScaleOut" && m.Parameters.Count == 3);
            tuScaleOut.Body.ExceptionHandlers.Clear(); tuScaleOut.Body.Variables.Clear(); tuScaleOut.Body.Instructions.Clear();
            var tsoIl = tuScaleOut.Body.GetILProcessor();
            tsoIl.Append(tsoIl.Create(OpCodes.Ldarg_0)); tsoIl.Append(tsoIl.Create(OpCodes.Ldarg_1)); tsoIl.Append(tsoIl.Create(OpCodes.Ldarg_2));
            tsoIl.Append(tsoIl.Create(OpCodes.Call, fastScaleOut)); tsoIl.Append(tsoIl.Create(OpCodes.Ret));

            var tuScaleTo = tweenUtil.Methods.Single(m => m.Name == "ScaleTo" && m.Parameters.Count == 4);
            tuScaleTo.Body.ExceptionHandlers.Clear(); tuScaleTo.Body.Variables.Clear(); tuScaleTo.Body.Instructions.Clear();
            var tstIl = tuScaleTo.Body.GetILProcessor();
            tstIl.Append(tstIl.Create(OpCodes.Ldarg_0)); tstIl.Append(tstIl.Create(OpCodes.Ldarg_1)); tstIl.Append(tstIl.Create(OpCodes.Ldarg_2)); tstIl.Append(tstIl.Create(OpCodes.Ldarg_3));
            tstIl.Append(tstIl.Create(OpCodes.Call, fastScaleTo)); tstIl.Append(tstIl.Create(OpCodes.Ret));

            // 21. Distant slime AI rethink (>35m from camera: 2.0s; <35m: exact 1.0s) in SlimeSubbehaviourPlexer.RegistryFixedUpdate
            var nextRethinkFld = plexer.Fields.Single(f => f.Name == "nextRethinkTime");
            var stNextRethink = plexFix.Body.Instructions.First(i => i.OpCode == OpCodes.Stfld && i.Operand == nextRethinkFld);
            var addRethink = stNextRethink.Previous;       // add
            var ldcOneRethink = addRethink.Previous;       // ldc.r4 1.0
            if (ldcOneRethink.OpCode == OpCodes.Ldc_R4)
            {
                pfxIl.InsertBefore(ldcOneRethink, pfxIl.Create(OpCodes.Ldarg_0));
                ldcOneRethink.OpCode = OpCodes.Call;
                ldcOneRethink.Operand = getSlimeRethink;
            }

            // 22. RegionMember.RegistryUpdate(): 15 Hz check (100m regions -> 1 frame <0.5m, -50% transform.position icalls!)
            var rmType = module.Types.Single(t => t.FullName == "MonomiPark.SlimeRancher.Regions.RegionMember");
            var rmUpd = rmType.Methods.Single(m => m.Name == "RegistryUpdate" && !m.HasParameters);
            var rmFirst = rmUpd.Body.Instructions[0];
            var rmil = rmUpd.Body.GetILProcessor();
            rmil.InsertBefore(rmFirst, rmil.Create(OpCodes.Call, shouldCheckRm));
            rmil.InsertBefore(rmFirst, rmil.Create(OpCodes.Brtrue, rmFirst));
            rmil.InsertBefore(rmFirst, rmil.Create(OpCodes.Ret));

            Console.WriteLine("Applied v20final GC/CPU pass (ControllerHit, FindConsumable.Keys, PhaseSiteDirector, CellDirector=" + cdOptCnt + ", CanSpawn, TrackContained, GadgetDirector, WeaponVacuum.Consume, VacColorAnimator, ProgressDirector.Values, DynamicBone=30Hz, Ambiance15Hz, WiiUFastTween, DistantSlimeAI, RegionMember15Hz)");

            // === v22 DEEP CPU & BUCKETPRUNER QUERY REDUCTION + ZERO-REBUILD HUD PASS ===
            // 23. vp_FPCamera.DoCameraCollision(): early-out immediately in 1st-person mode (Slime Rancher is 1st-person ONLY!)
            //     Eliminates 100% of DoCameraCollision O(N) BucketPruner Physics.Linecast (-0.55ms Cemu / -1.0ms Wii U!)
            var fpCamType = module.Types.Single(t => t.FullName == "vp_FPCamera");
            var doCamCol = fpCamType.Methods.Single(m => m.Name == "DoCameraCollision" && !m.HasParameters);
            var camPlayerFld = fpCamType.Fields.Single(f => f.Name == "m_Player");
            var camIsFpCall = doCamCol.Body.Instructions.First(i => i.Operand is MethodReference mr && mr.Name == "Invoke");
            var camIsFpGetFld = camIsFpCall.Previous.Operand as FieldReference;
            var camIsFpValFld = camIsFpCall.Previous.Previous.Operand as FieldReference;
            var dccFirst = doCamCol.Body.Instructions[0];
            var dccIl = doCamCol.Body.GetILProcessor();
            dccIl.InsertBefore(dccFirst, dccIl.Create(OpCodes.Ldarg_0));
            dccIl.InsertBefore(dccFirst, dccIl.Create(OpCodes.Ldfld, camPlayerFld));
            dccIl.InsertBefore(dccFirst, dccIl.Create(OpCodes.Ldfld, camIsFpValFld));
            dccIl.InsertBefore(dccFirst, dccIl.Create(OpCodes.Ldfld, camIsFpGetFld));
            dccIl.InsertBefore(dccFirst, dccIl.Create(OpCodes.Callvirt, (MethodReference)camIsFpCall.Operand));
            dccIl.InsertBefore(dccFirst, dccIl.Create(OpCodes.Brfalse, dccFirst));
            dccIl.InsertBefore(dccFirst, dccIl.Create(OpCodes.Ret));

            // 24. vp_Controller.StoreGroundInfo(): throttle redundant O(N) BucketPruner SphereCast (15 Hz moving / 7.5 Hz idle; 30 Hz airborne!)
            var vpCtrlType = module.Types.Single(t => t.FullName == "vp_Controller");
            var storeGnd = vpCtrlType.Methods.Single(m => m.Name == "StoreGroundInfo" && !m.HasParameters);
            var sgGrounded = vpCtrlType.Fields.Single(f => f.Name == "m_Grounded");
            var sgHitTr = vpCtrlType.Fields.Single(f => f.Name == "m_GroundHitTransform");
            var sgVel = vpCtrlType.Fields.Single(f => f.Name == "m_Velocity");
            var sgFirst = storeGnd.Body.Instructions[0];
            var sgil = storeGnd.Body.GetILProcessor();
            sgil.InsertBefore(sgFirst, sgil.Create(OpCodes.Ldarg_0));
            sgil.InsertBefore(sgFirst, sgil.Create(OpCodes.Ldfld, sgGrounded));
            sgil.InsertBefore(sgFirst, sgil.Create(OpCodes.Ldarg_0));
            sgil.InsertBefore(sgFirst, sgil.Create(OpCodes.Ldfld, sgHitTr));
            sgil.InsertBefore(sgFirst, sgil.Create(OpCodes.Ldarg_0));
            sgil.InsertBefore(sgFirst, sgil.Create(OpCodes.Ldfld, sgVel));
            sgil.InsertBefore(sgFirst, sgil.Create(OpCodes.Call, shouldSkipGcast));
            sgil.InsertBefore(sgFirst, sgil.Create(OpCodes.Brfalse, sgFirst));
            sgil.InsertBefore(sgFirst, sgil.Create(OpCodes.Ret));

            // 25. vp_FPWeapon.UpdateRetraction(bool): 10 Hz (smoothed by weapon spring -> -67% O(N) BucketPruner Linecasts!)
            var fpWpnType = module.Types.Single(t => t.FullName == "vp_FPWeapon");
            var updRetract = fpWpnType.Methods.Single(m => m.Name == "UpdateRetraction" && m.Parameters.Count == 1);
            var urFirst = updRetract.Body.Instructions[0];
            var uril = updRetract.Body.GetILProcessor();
            uril.InsertBefore(urFirst, uril.Create(OpCodes.Call, shouldRunRetract));
            uril.InsertBefore(urFirst, uril.Create(OpCodes.Brtrue, urFirst));
            uril.InsertBefore(urFirst, uril.Create(OpCodes.Ret));

            // 26. UIDetector.Update(): 15 Hz (instant on any interact/rotate press -> -50% O(N) BucketPruner Raycasts + 6x GetComponent!)
            var uiDetType = module.Types.Single(t => t.FullName == "UIDetector");
            var uiDetUpd = uiDetType.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var udFirst = uiDetUpd.Body.Instructions[0];
            var udil = uiDetUpd.Body.GetILProcessor();
            udil.InsertBefore(udFirst, udil.Create(OpCodes.Call, shouldRunUiDet));
            udil.InsertBefore(udFirst, udil.Create(OpCodes.Brtrue, udFirst));
            udil.InsertBefore(udFirst, udil.Create(OpCodes.Ret));

            // 27. WeaponVacuum.UpdateTargetingInfo(): 10 Hz HUD label refresh (-67% O(N) BucketPruner Raycasts!)
            var wvTarg = wvType.Methods.Single(m => m.Name == "UpdateTargetingInfo" && !m.HasParameters);
            var wtFirst = wvTarg.Body.Instructions[0];
            var wtil = wvTarg.Body.GetILProcessor();
            wtil.InsertBefore(wtFirst, wtil.Create(OpCodes.Call, shouldRunTargRay));
            wtil.InsertBefore(wtFirst, wtil.Create(OpCodes.Brtrue, wtFirst));
            wtil.InsertBefore(wtFirst, wtil.Create(OpCodes.Ret));

            // 28. SlimeSubbehaviourPlexer.IsGrounded (distant slimes >25m: 0.55s cache) + IsNearGrounded (fast-path when already grounded!)
            var isGnd = plexer.Methods.Single(m => m.Name == "IsGrounded" && !m.HasParameters);
            var wasGndFld = plexer.Fields.Single(f => f.Name == "wasGrounded");
            var nextGndFld = plexer.Fields.Single(f => f.Name == "nextGroundCheckTime");
            var getFixedTimeRef = isGnd.Body.Instructions.Select(i => i.Operand as MethodReference).First(r => r != null && r.Name == "get_fixedTime");
            var igConst = isGnd.Body.Instructions.First(i => i.OpCode == OpCodes.Ldc_R4 && Math.Abs((float)i.Operand - 0.25f) < 0.01f);
            var igil = isGnd.Body.GetILProcessor();
            igil.InsertBefore(igConst, igil.Create(OpCodes.Ldarg_0));
            igConst.OpCode = OpCodes.Call;
            igConst.Operand = getSlimeGndInt;

            var isNearGnd = plexer.Methods.Single(m => m.Name == "IsNearGrounded" && m.Parameters.Count == 1);
            var ingFirst = isNearGnd.Body.Instructions[0];
            var ingil = isNearGnd.Body.GetILProcessor();
            ingil.InsertBefore(ingFirst, ingil.Create(OpCodes.Ldarg_0));
            ingil.InsertBefore(ingFirst, ingil.Create(OpCodes.Ldfld, wasGndFld));
            ingil.InsertBefore(ingFirst, ingil.Create(OpCodes.Brfalse, ingFirst));
            ingil.InsertBefore(ingFirst, ingil.Create(OpCodes.Call, getFixedTimeRef));
            ingil.InsertBefore(ingFirst, ingil.Create(OpCodes.Ldarg_0));
            ingil.InsertBefore(ingFirst, ingil.Create(OpCodes.Ldfld, nextGndFld));
            ingil.InsertBefore(ingFirst, ingil.Create(OpCodes.Bge_Un, ingFirst));
            ingil.InsertBefore(ingFirst, ingil.Create(OpCodes.Ldc_I4_1));
            ingil.InsertBefore(ingFirst, ingil.Create(OpCodes.Ret));

            // 29. Stop per-frame HUD Root Canvas rebuilds in CrosshairUI.Update, HudUI.Update, TargetingUI.Update!
            var chType = module.Types.Single(t => t.FullName == "CrosshairUI");
            var chUpd = chType.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var chIl = chUpd.Body.GetILProcessor();
            foreach (var ins in chUpd.Body.Instructions.ToArray())
            {
                if (ins.OpCode == OpCodes.Callvirt && ins.Operand is MethodReference mr && mr.Name == "set_color" && mr.DeclaringType.Name == "Graphic")
                {
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = setGraphicCol;
                }
            }
            // Replace trailing `ldfld hudCrosshairScale (x3); newobj Vector3; callvirt set_localScale` -> `ldfld hudCrosshairScale; call SetCrosshairScale`
            var setScaleIns = chUpd.Body.Instructions.Last(i => i.Operand is MethodReference mr && mr.Name == "set_localScale");
            var newVecIns = setScaleIns.Previous;   // newobj Vector3(s,s,s)
            var ldFld3 = newVecIns.Previous;        // ldfld hudCrosshairScale
            var ldArg3 = ldFld3.Previous;           // ldarg.0
            var ldFld2 = ldArg3.Previous;           // ldfld hudCrosshairScale
            var ldArg2 = ldFld2.Previous;           // ldarg.0
            chIl.Remove(ldArg2);
            chIl.Remove(ldFld2);
            chIl.Remove(ldArg3);
            chIl.Remove(ldFld3);
            chIl.Remove(newVecIns);
            setScaleIns.OpCode = OpCodes.Call;
            setScaleIns.Operand = setCrossScale;

            int safeEnCnt = 0;
            foreach (var uiName in new[] { "HudUI", "TargetingUI" })
            {
                var ut = module.Types.Single(t => t.FullName == uiName);
                var um = ut.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
                foreach (var ins in um.Body.Instructions)
                {
                    if (ins.OpCode == OpCodes.Callvirt && ins.Operand is MethodReference mr &&
                        mr.DeclaringType.FullName == "UnityEngine.Behaviour" && mr.Name == "set_enabled")
                    {
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = safeSetEnabled;
                        safeEnCnt++;
                    }
                }
            }

            // 30. CellDirector.Update(): immediate early-out when region.Hibernated (skips 119/121 sleeping world cells!)
            var cdRegFld = cellDir.Fields.Single(f => f.Name == "region");
            var getHibRef = cdUpd.Body.Instructions.Select(i => i.Operand as MethodReference).First(r => r != null && r.Name == "get_Hibernated");
            var cdFirst = cdUpd.Body.Instructions[0];
            var cdil = cdUpd.Body.GetILProcessor();
            cdil.InsertBefore(cdFirst, cdil.Create(OpCodes.Ldarg_0));
            cdil.InsertBefore(cdFirst, cdil.Create(OpCodes.Ldfld, cdRegFld));
            cdil.InsertBefore(cdFirst, cdil.Create(OpCodes.Brfalse, cdFirst));
            cdil.InsertBefore(cdFirst, cdil.Create(OpCodes.Ldarg_0));
            cdil.InsertBefore(cdFirst, cdil.Create(OpCodes.Ldfld, cdRegFld));
            cdil.InsertBefore(cdFirst, cdil.Create(OpCodes.Callvirt, getHibRef));
            cdil.InsertBefore(cdFirst, cdil.Create(OpCodes.Brfalse, cdFirst));
            cdil.InsertBefore(cdFirst, cdil.Create(OpCodes.Ret));

            // 31. RegionLoader.Update(): raise recheck distance 1m^2 -> 25m^2 (5m vs 42m WakeSize / 100m LoadSize -> eliminates boundary thrash!)
            var rlType = module.Types.Single(t => t.FullName == "MonomiPark.SlimeRancher.Regions.RegionLoader");
            var rlUpd = rlType.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var rlDistConst = rlUpd.Body.Instructions.First(i => i.OpCode == OpCodes.Ldc_R4 && Math.Abs((float)i.Operand - 1.0f) < 0.01f);
            rlDistConst.Operand = 25.0f;

            // 32. InputDirector.Update(): skip PC-only Input.GetAxisRaw("Mouse X"/"Mouse Y") string-hash icalls every frame!
            var idType = module.Types.Single(t => t.FullName == "InputDirector");
            var idUpd = idType.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var idil = idUpd.Body.GetILProcessor();
            int mouseAxisSkipped = 0;
            foreach (var ins in idUpd.Body.Instructions.ToArray())
            {
                if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference mr &&
                    mr.DeclaringType.FullName == "UnityEngine.Input" && mr.Name == "GetAxisRaw" &&
                    ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldstr)
                {
                    idil.Remove(ins.Previous);
                    ins.OpCode = OpCodes.Ldc_R4;
                    ins.Operand = 0.0f;
                    mouseAxisSkipped++;
                }
            }

            Console.WriteLine("Applied v22 CPU/BucketPruner/HUD pass (DoCameraCollision, StoreGroundInfo, UpdateRetraction, UIDetector, TargetingRay, PlexerGround, Crosshair+Hud+Targeting SafeSetEnabled=" + safeEnCnt + ", CellDirHib, RegionLoader3m, MouseAxis=" + mouseAxisSkipped + ")");

            // === v25 30-FPS-EVERYWHERE (DRY REEF & MOSS BLANKET) + ROCK-SOLID SAVE & QUIT ===
            var prepQuit = wiiuRt.Methods.Single(m => m.Name == "PrepareQuitToMainMenu");
            var shouldRunHud = wiiuFast.Methods.Single(m => m.Name == "ShouldRunHudUpdate");
            var tuneCellDir = wiiuFast.Methods.Single(m => m.Name == "TuneCellDirector");
            var shouldSkipRb = wiiuFast.Methods.Single(m => m.Name == "ShouldSkipRubberBone");
            var shouldSkipPlexer = wiiuFast.Methods.Single(m => m.Name == "ShouldSkipSlimePlexer");
            var shouldRunSectrLate = wiiuFast.Methods.Single(m => m.Name == "ShouldRunSectrLateUpdate");
            var shouldSkipAmbPart = wiiuFast.Methods.Single(m => m.Name == "ShouldSkipAmbientParticle");

            // 1. PauseMenu.Quit(): reclaim GC heap & restore timeScale BEFORE SaveAllNow() + LoadScene("MainMenu")!
            var pauseMenuType = module.Types.Single(t => t.FullName == "PauseMenu");
            var pmQuit = pauseMenuType.Methods.Single(m => m.Name == "Quit" && !m.HasParameters);
            var pmqFirst = pmQuit.Body.Instructions[0];
            pmQuit.Body.GetILProcessor().InsertBefore(pmqFirst, Instruction.Create(OpCodes.Call, prepQuit));

            // 2. HudUI.Update(): skip when paused (kills 700 KB/s paused GC leak!) & throttle to 6 Hz during play
            var hudUiType25 = module.Types.Single(t => t.FullName == "HudUI");
            var hudUpd25 = hudUiType25.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var huFirst = hudUpd25.Body.Instructions[0];
            var huIl = hudUpd25.Body.GetILProcessor();
            huIl.InsertBefore(huFirst, huIl.Create(OpCodes.Call, shouldRunHud));
            huIl.InsertBefore(huFirst, huIl.Create(OpCodes.Brtrue, huFirst));
            huIl.InsertBefore(huFirst, huIl.Create(OpCodes.Ret));

            // 3. CellDirector.Awake(): cap wild spawn pileups (<=12 slimes, <=6 animals/cell; Ranch untouched!)
            var cdType25 = module.Types.Single(t => t.FullName == "CellDirector");
            var cdAwake25 = cdType25.Methods.Single(m => m.Name == "Awake" && !m.HasParameters);
            var cdAwRet = cdAwake25.Body.Instructions[cdAwake25.Body.Instructions.Count - 1];
            var cdAwIl = cdAwake25.Body.GetILProcessor();
            cdAwIl.InsertBefore(cdAwRet, cdAwIl.Create(OpCodes.Ldarg_0));
            cdAwIl.InsertBefore(cdAwRet, cdAwIl.Create(OpCodes.Call, tuneCellDir));

            // 4. RubberBoneEffect.LateUpdate(): skip 4-bone jiggle beyond 20m or while paused (saves U2!)
            var rbeFirst25 = rbeLate.Body.Instructions[0];
            var rbeIl25 = rbeLate.Body.GetILProcessor();
            rbeIl25.InsertBefore(rbeFirst25, rbeIl25.Create(OpCodes.Ldarg_0));
            rbeIl25.InsertBefore(rbeFirst25, rbeIl25.Create(OpCodes.Call, compGetTf));
            rbeIl25.InsertBefore(rbeFirst25, rbeIl25.Create(OpCodes.Call, shouldSkipRb));
            rbeIl25.InsertBefore(rbeFirst25, rbeIl25.Create(OpCodes.Brfalse, rbeFirst25));
            rbeIl25.InsertBefore(rbeFirst25, rbeIl25.Create(OpCodes.Ret));

            // 5. SlimeSubbehaviourPlexer.RegistryFixedUpdate(): <=20m non-captive 15 Hz, >20m 5 Hz (saves F!)
            var plexer25 = module.Types.Single(t => t.FullName == "SlimeSubbehaviourPlexer");
            var plexFix25 = plexer25.Methods.Single(m => m.Name == "RegistryFixedUpdate" && !m.HasParameters);
            var plexIsCaptive = plexer25.Methods.Single(m => m.Name == "IsCaptive" && !m.HasParameters);
            var pfFirst25 = plexFix25.Body.Instructions[0];
            var pfIl25 = plexFix25.Body.GetILProcessor();
            pfIl25.InsertBefore(pfFirst25, pfIl25.Create(OpCodes.Ldarg_0));
            pfIl25.InsertBefore(pfFirst25, pfIl25.Create(OpCodes.Ldarg_0));
            pfIl25.InsertBefore(pfFirst25, pfIl25.Create(OpCodes.Call, plexIsCaptive));
            pfIl25.InsertBefore(pfFirst25, pfIl25.Create(OpCodes.Call, shouldSkipPlexer));
            pfIl25.InsertBefore(pfFirst25, pfIl25.Create(OpCodes.Brfalse, pfFirst25));
            pfIl25.InsertBefore(pfFirst25, pfIl25.Create(OpCodes.Ret));

            // 6. SECTRDirector.LateUpdate(): 15 Hz bounds tracking (saves U2!)
            var sectrDir25 = module.Types.Single(t => t.FullName == "SECTRDirector");
            var sectrLate = sectrDir25.Methods.Single(m => m.Name == "LateUpdate" && !m.HasParameters);
            var slFirst = sectrLate.Body.Instructions[0];
            var slIl = sectrLate.Body.GetILProcessor();
            slIl.InsertBefore(slFirst, slIl.Create(OpCodes.Call, shouldRunSectrLate));
            slIl.InsertBefore(slFirst, slIl.Create(OpCodes.Brtrue, slFirst));
            slIl.InsertBefore(slFirst, slIl.Create(OpCodes.Ret));

            // 7. PooledSceneParticle.InitParticle(): skip distant (>36m) decorative Pollen/Mist/Leaves (saves Moss U1 & R!)
            var pspType25 = module.Types.Single(t => t.FullName == "PooledSceneParticle");
            var pspInit = pspType25.Methods.Single(m => m.Name == "InitParticle" && !m.HasParameters);
            var pspFirst = pspInit.Body.Instructions[0];
            var pspIl = pspInit.Body.GetILProcessor();
            pspIl.InsertBefore(pspFirst, pspIl.Create(OpCodes.Ldarg_0));
            pspIl.InsertBefore(pspFirst, pspIl.Create(OpCodes.Call, shouldSkipAmbPart));
            pspIl.InsertBefore(pspFirst, pspIl.Create(OpCodes.Brfalse, pspFirst));
            pspIl.InsertBefore(pspFirst, pspIl.Create(OpCodes.Ret));
            Console.WriteLine("Applied v25 30-FPS-Everywhere + SafeQuit pass (PrepareQuitGC, HudUI-6Hz, CellDirCap, Rubber20m, Plexer24m, SECTRLate15Hz, AmbientPart36m)");

            // === v26 CONSOLE OVERHAUL: MapUI 3D-Pause + PediaUI RectMask2D + Distant Slime U1 + SECTR Audio Raycast Throttle ===
            var onMapVis = wiiuRt.Methods.Single(m => m.Name == "OnMapVisibilityChanged");
            var installOnPedia = wiiuGate.Methods.Single(m => m.Name == "InstallOnPedia");
            var shouldSkipFace = wiiuFast.Methods.Single(m => m.Name == "ShouldSkipSlimeFace");
            var shouldSkipSim = wiiuFast.Methods.Single(m => m.Name == "ShouldSkipSlimeSim");
            var shouldRunSectrAud = wiiuFast.Methods.Single(m => m.Name == "ShouldRunSectrAudioZone");

            // 1. MapUI.OnEnable / OnDisable: replace ForceStencilClear toggle with 3D camera pause + RectMask2D!
            var mapUiType = module.Types.Single(t => t.FullName == "MapUI");
            var mapOnEn = mapUiType.Methods.Single(m => m.Name == "OnEnable" && !m.HasParameters);
            mapOnEn.Body.ExceptionHandlers.Clear();
            mapOnEn.Body.Variables.Clear();
            mapOnEn.Body.Instructions.Clear();
            var moeil = mapOnEn.Body.GetILProcessor();
            moeil.Append(moeil.Create(OpCodes.Ldarg_0));
            moeil.Append(moeil.Create(OpCodes.Ldc_I4_1));
            moeil.Append(moeil.Create(OpCodes.Call, onMapVis));
            moeil.Append(moeil.Create(OpCodes.Ret));

            var mapOnDis = mapUiType.Methods.Single(m => m.Name == "OnDisable" && !m.HasParameters);
            mapOnDis.Body.ExceptionHandlers.Clear();
            mapOnDis.Body.Variables.Clear();
            mapOnDis.Body.Instructions.Clear();
            var modil = mapOnDis.Body.GetILProcessor();
            modil.Append(modil.Create(OpCodes.Ldarg_0));
            modil.Append(modil.Create(OpCodes.Ldc_I4_0));
            modil.Append(modil.Create(OpCodes.Call, onMapVis));
            modil.Append(modil.Create(OpCodes.Ret));

            // 2. PediaUI.Awake: convert ScrollView stencil Masks -> RectMask2D (kills 66ms Slimepedia U2 lag!)
            var pediaUiType = module.Types.Single(t => t.FullName == "PediaUI");
            var pediaAwake = pediaUiType.Methods.Single(m => m.Name == "Awake" && !m.HasParameters);
            var paRet = pediaAwake.Body.Instructions[pediaAwake.Body.Instructions.Count - 1];
            var paIl = pediaAwake.Body.GetILProcessor();
            paIl.InsertBefore(paRet, paIl.Create(OpCodes.Ldarg_0));
            paIl.InsertBefore(paRet, paIl.Create(OpCodes.Call, installOnPedia));

            // 3. SlimeFaceAnimator.RegistryUpdate(): skip >20m (blinking/expressions sub-pixel!)
            var faceType = module.Types.Single(t => t.FullName == "SlimeFaceAnimator");
            var faceUpd = faceType.Methods.Single(m => m.Name == "RegistryUpdate" && !m.HasParameters);
            var fuFirst = faceUpd.Body.Instructions[0];
            var fuIl = faceUpd.Body.GetILProcessor();
            fuIl.InsertBefore(fuFirst, fuIl.Create(OpCodes.Ldarg_0));
            fuIl.InsertBefore(fuFirst, fuIl.Create(OpCodes.Call, shouldSkipFace));
            fuIl.InsertBefore(fuFirst, fuIl.Create(OpCodes.Brfalse, fuFirst));
            fuIl.InsertBefore(fuFirst, fuIl.Create(OpCodes.Ret));

            // 4. SlimeEmotions / SlimeEat / SlimeFeral / DestroyAfterTime RegistryUpdate(): 7.5 Hz <=22m, 3 Hz >22m (uses WorldTime()!)
            foreach (var stName in new[] { "SlimeEmotions", "SlimeEat", "SlimeFeral", "DestroyAfterTime" })
            {
                var st = module.Types.Single(t => t.FullName == stName);
                var sm = st.Methods.Single(m => m.Name == "RegistryUpdate" && !m.HasParameters);
                var sf0 = sm.Body.Instructions[0];
                var sfil = sm.Body.GetILProcessor();
                sfil.InsertBefore(sf0, sfil.Create(OpCodes.Ldarg_0));
                sfil.InsertBefore(sf0, sfil.Create(OpCodes.Call, shouldSkipSim));
                sfil.InsertBefore(sf0, sfil.Create(OpCodes.Brfalse, sf0));
                sfil.InsertBefore(sf0, sfil.Create(OpCodes.Ret));
            }

            // 5. SECTR_RegionSource.Update & SECTR_AudioEnvironmentZone.Update: 7.5 Hz (-75% ambient audio raycasts!)
            foreach (var atName in new[] { "SECTR_RegionSource", "SECTR_AudioEnvironmentZone" })
            {
                var at = module.Types.Single(t => t.FullName == atName);
                var am = at.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
                var af0 = am.Body.Instructions[0];
                var afil = am.Body.GetILProcessor();
                afil.InsertBefore(af0, afil.Create(OpCodes.Call, shouldRunSectrAud));
                afil.InsertBefore(af0, afil.Create(OpCodes.Brtrue, af0));
                afil.InsertBefore(af0, afil.Create(OpCodes.Ret));
            }
            Console.WriteLine("Applied v26 Console Overhaul IL pass (MapUI-3DPause, Pedia-RectMask2D, SlimeFace20m, SlimeSim22m-7.5Hz, SECTR-Audio7.5Hz)");

            // === v32 CORE 2 SIMD SPATIAL CULLING + CORE 1 F/U1/U2 HOTSPOT KILLERS + ZERO-GC PASS ===
            var onIdentAwake = wiiuRt.Methods.Single(m => m.Name == "OnIdentifiableAwake");
            var onPodActivate = wiiuRt.Methods.Single(m => m.Name == "OnTreasurePodActivate");
            var applyFaceMats = wiiuFast.Methods.Single(m => m.Name == "ApplySlimeFaceMats");
            var syncSleepGd = wiiuFast.Methods.Single(m => m.Name == "SyncAndSleepGadgetDeactivator");
            var onGadgetChg = wiiuFast.Methods.Single(m => m.Name == "OnGadgetModeChanged");
            var shouldSkipMoveGd = wiiuFast.Methods.Single(m => m.Name == "ShouldSkipMoveGadget");
            var shouldSkipRc = wiiuFast.Methods.Single(m => m.Name == "ShouldSkipResourceCycle");
            var shouldShakeRc = wiiuFast.Methods.Single(m => m.Name == "ShouldShakeResource");
            var shouldRunSr = wiiuFast.Methods.Single(m => m.Name == "ShouldRunSpawnResource");
            var wakeFireCol = wiiuFast.Methods.Single(m => m.Name == "WakeFireColumn");
            var shouldRunFireCol = wiiuFast.Methods.Single(m => m.Name == "ShouldRunFireColumn");
            var shouldSkipRot = wiiuFast.Methods.Single(m => m.Name == "ShouldSkipRotateObject");
            var shouldSkipKu = wiiuFast.Methods.Single(m => m.Name == "ShouldSkipKeepUpright");
            var updSlimeDrag = wiiuFast.Methods.Single(m => m.Name == "UpdateSlimeDrag");
            var shouldSkipChk = wiiuFast.Methods.Single(m => m.Name == "ShouldSkipChickenMove");
            var shouldSkipDist = wiiuFast.Methods.Single(m => m.Name == "ShouldSkipDistantUpdate");
            var shouldRunSlimenado = wiiuFast.Methods.Single(m => m.Name == "ShouldRunSlimenadoRay");
            var filterNonNullCols = wiiuFast.Methods.Single(m => m.Name == "FilterNonNullColliders");
            var sharedFireList = wiiuFast.Methods.Single(m => m.Name == "GetSharedFireColumnList");
            var sharedFireWeights = wiiuFast.Methods.Single(m => m.Name == "GetSharedFireColumnWeights");
            var pickFireCol = wiiuFast.Methods.Single(m => m.Name == "PickFireColumn");

            // 1. Hook Identifiable.Awake() -> WiiUSlimeRuntime.OnIdentifiableAwake(this)
            //    (Spawn-time Slime/Largo/Hen LODGroup retune, single-pass LOD2 3->1 collapse, Core 2 spatial registration!)
            var identType = module.Types.Single(t => t.FullName == "Identifiable");
            var identAwake = identType.Methods.Single(m => m.Name == "Awake" && !m.HasParameters);
            var iaRet = identAwake.Body.Instructions[identAwake.Body.Instructions.Count - 1];
            var iaIl = identAwake.Body.GetILProcessor();
            var iaHook = iaIl.Create(OpCodes.Ldarg_0);
            iaIl.InsertBefore(iaRet, iaHook);
            iaIl.InsertBefore(iaRet, iaIl.Create(OpCodes.Call, onIdentAwake));
            foreach (var bi in identAwake.Body.Instructions)
                if (bi.Operand == iaRet) bi.Operand = iaHook;

            // 2. Hook TreasurePod.Activate() -> WiiUSlimeRuntime.OnTreasurePodActivate(this)
            //    (Wakes sleeping closed TreasurePod Animator immediately before set_CurrState(OPEN)!)
            var podType = module.Types.Single(t => t.FullName == "TreasurePod");
            var podAct = podType.Methods.Single(m => m.Name == "Activate" && !m.HasParameters);
            var setCurrStateIns = podAct.Body.Instructions.First(i => i.Operand is MethodReference pmr && pmr.Name == "set_CurrState");
            var podIl = podAct.Body.GetILProcessor();
            podIl.InsertBefore(setCurrStateIns, podIl.Create(OpCodes.Ldarg_0));
            podIl.InsertBefore(setCurrStateIns, podIl.Create(OpCodes.Call, onPodActivate));

            // 3. Zero-GC SlimeFaceAnimator/State.ApplyMats(Material eyes, Material mouth)
            //    (Eliminates Material[3] allocation every blink, skips disabled/invisible & collapsed 1-mat LOD2 renderers!)
            var sfaStateType = faceType.NestedTypes.Single(nt => nt.Name == "State");
            var sfaApplyMats = sfaStateType.Methods.Single(m => m.Name == "ApplyMats" && m.Parameters.Count == 2);
            var sfaStateAnimFld = sfaStateType.Fields.Single(f => f.Name == "anim");
            var sfaRendsFld = faceType.Fields.Single(f => f.Name == "renderers");
            sfaApplyMats.Body.ExceptionHandlers.Clear();
            sfaApplyMats.Body.Variables.Clear();
            sfaApplyMats.Body.Instructions.Clear();
            var amIl = sfaApplyMats.Body.GetILProcessor();
            amIl.Append(amIl.Create(OpCodes.Ldarg_0));
            amIl.Append(amIl.Create(OpCodes.Ldfld, sfaStateAnimFld));
            amIl.Append(amIl.Create(OpCodes.Ldfld, sfaRendsFld));
            amIl.Append(amIl.Create(OpCodes.Ldarg_1));
            amIl.Append(amIl.Create(OpCodes.Ldarg_2));
            amIl.Append(amIl.Create(OpCodes.Call, applyFaceMats));
            amIl.Append(amIl.Create(OpCodes.Ret));

            // 4. Event-drive GadgetSite (479) & DeactivateBasedOnGadgetMode (479) (-958 Update()/frame -> 0!)
            //    4a. Rename empty IdHandler.Update() -> __WiiUNoOpUpdate() so Unity C++ UpdateManager drops all 479 GadgetSites!
            var idHandlerType = module.Types.Single(t => t.FullName == "IdHandler");
            var idHandlerUpd = idHandlerType.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            idHandlerUpd.Name = "__WiiUNoOpUpdate";

            //    4b. Event-drive DeactivateBasedOnGadgetMode.Update() via PlayerState.set_InGadgetMode!
            var dbgmType = module.Types.Single(t => t.FullName == "DeactivateBasedOnGadgetMode");
            var dbgmUpd = dbgmType.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var dbgmToDeact = dbgmType.Fields.Single(f => f.Name == "toDeactivate");
            var dbgmPs = dbgmType.Fields.Single(f => f.Name == "playerState");
            var dbgmActOff = dbgmType.Fields.Single(f => f.Name == "activateOnModeOff");
            dbgmUpd.Body.ExceptionHandlers.Clear();
            dbgmUpd.Body.Variables.Clear();
            dbgmUpd.Body.Instructions.Clear();
            var dbgmIl = dbgmUpd.Body.GetILProcessor();
            dbgmIl.Append(dbgmIl.Create(OpCodes.Ldarg_0));
            dbgmIl.Append(dbgmIl.Create(OpCodes.Ldarg_0)); dbgmIl.Append(dbgmIl.Create(OpCodes.Ldfld, dbgmToDeact));
            dbgmIl.Append(dbgmIl.Create(OpCodes.Ldarg_0)); dbgmIl.Append(dbgmIl.Create(OpCodes.Ldfld, dbgmPs));
            dbgmIl.Append(dbgmIl.Create(OpCodes.Ldarg_0)); dbgmIl.Append(dbgmIl.Create(OpCodes.Ldfld, dbgmActOff));
            dbgmIl.Append(dbgmIl.Create(OpCodes.Call, syncSleepGd));
            dbgmIl.Append(dbgmIl.Create(OpCodes.Ret));

            var psType32 = module.Types.Single(t => t.FullName == "PlayerState");
            var psSetGm = psType32.Methods.Single(m => m.Name == "set_InGadgetMode" && m.Parameters.Count == 1);
            var psGmFld = psType32.Fields.Single(f => f.Name == "<InGadgetMode>k__BackingField");
            var psOldLoc = new VariableDefinition(module.TypeSystem.Boolean);
            psSetGm.Body.Variables.Add(psOldLoc);
            psSetGm.Body.InitLocals = true;
            var psFirst = psSetGm.Body.Instructions[0];
            var psRet = psSetGm.Body.Instructions[psSetGm.Body.Instructions.Count - 1];
            var psIl = psSetGm.Body.GetILProcessor();
            psIl.InsertBefore(psFirst, psIl.Create(OpCodes.Ldarg_0));
            psIl.InsertBefore(psFirst, psIl.Create(OpCodes.Ldfld, psGmFld));
            psIl.InsertBefore(psFirst, psIl.Create(OpCodes.Stloc, psOldLoc));
            // Fire OnGadgetModeChanged AFTER <InGadgetMode>k__BackingField has been updated!
            psIl.InsertBefore(psRet, psIl.Create(OpCodes.Ldloc, psOldLoc));
            psIl.InsertBefore(psRet, psIl.Create(OpCodes.Ldarg_1));
            psIl.InsertBefore(psRet, psIl.Create(OpCodes.Call, onGadgetChg));

            //    4c. Early-out MoveBasedOnGadgetMode.Update() once lerpVal has reached rest (0 or 1)!
            var mbgmType = module.Types.Single(t => t.FullName == "MoveBasedOnGadgetMode");
            var mbgmUpd = mbgmType.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var mbgmLerp = mbgmType.Fields.Single(f => f.Name == "lerpVal");
            var mbgmPs = mbgmType.Fields.Single(f => f.Name == "playerState");
            var mbgmFirst = mbgmUpd.Body.Instructions[0];
            var mbgmIl = mbgmUpd.Body.GetILProcessor();
            mbgmIl.InsertBefore(mbgmFirst, mbgmIl.Create(OpCodes.Ldarg_0));
            mbgmIl.InsertBefore(mbgmFirst, mbgmIl.Create(OpCodes.Ldfld, mbgmLerp));
            mbgmIl.InsertBefore(mbgmFirst, mbgmIl.Create(OpCodes.Ldarg_0));
            mbgmIl.InsertBefore(mbgmFirst, mbgmIl.Create(OpCodes.Ldfld, mbgmPs));
            mbgmIl.InsertBefore(mbgmFirst, mbgmIl.Create(OpCodes.Call, shouldSkipMoveGd));
            mbgmIl.InsertBefore(mbgmFirst, mbgmIl.Create(OpCodes.Brfalse, mbgmFirst));
            mbgmIl.InsertBefore(mbgmFirst, mbgmIl.Create(OpCodes.Ret));

            // 5. Neutralize 1,956 SpawnJoint FixedJoint wakeups + throttle distant ResourceCycle.RegistryUpdate (5 Hz >18m/offscreen)
            var rcType = module.Types.Single(t => t.FullName == "ResourceCycle");
            var rcUpd = rcType.Methods.Single(m => m.Name == "RegistryUpdate" && !m.HasParameters);
            var rcPrep = rcType.Fields.Single(f => f.Name == "preparingToRelease");
            var rcAddRip = rcType.Fields.Single(f => f.Name == "additionalRipenessDelegate");
            var rcRotMat = rcType.Fields.Single(f => f.Name == "rotInProgressMat");
            var rcToShake = rcType.Fields.Single(f => f.Name == "toShake");
            var rcIl = rcUpd.Body.GetILProcessor();
            // 5a. Gate distant/offscreen ripe-fruit Random.insideUnitSphere -> toShake.localPosition jitter!
            var randSphereIns = rcUpd.Body.Instructions.First(i => i.Operand is MethodReference rmr && rmr.Name == "get_insideUnitSphere");
            // Walk back to `ldarg.0; ldfld toShake` and forward to `set_localPosition` -> next ins (`br IL_0165`)
            var shakeStart = randSphereIns;
            while (shakeStart != null && !(shakeStart.OpCode == OpCodes.Ldfld && shakeStart.Operand == rcToShake))
                shakeStart = shakeStart.Previous;
            shakeStart = shakeStart.Previous; // ldarg.0
            var setShakeLoc = randSphereIns;
            while (setShakeLoc != null && !(setShakeLoc.Operand is MethodReference smr && smr.Name == "set_localPosition"))
                setShakeLoc = setShakeLoc.Next;
            var afterShake = setShakeLoc.Next; // br IL_0165
            rcIl.InsertBefore(shakeStart, rcIl.Create(OpCodes.Ldarg_0));
            rcIl.InsertBefore(shakeStart, rcIl.Create(OpCodes.Call, shouldShakeRc));
            rcIl.InsertBefore(shakeStart, rcIl.Create(OpCodes.Brfalse, afterShake));
            // 5b. Throttle distant/offscreen ResourceCycle.RegistryUpdate to 5 Hz (after Time.timeScale == 0 check!)
            var rcRet0 = rcUpd.Body.Instructions.First(i => i.OpCode == OpCodes.Ret);
            var rcAfterTs = rcRet0.Next;
            var rcCheckStart = rcIl.Create(OpCodes.Ldarg_0);
            rcIl.InsertBefore(rcAfterTs, rcCheckStart);
            rcIl.InsertBefore(rcAfterTs, rcIl.Create(OpCodes.Ldarg_0));
            rcIl.InsertBefore(rcAfterTs, rcIl.Create(OpCodes.Ldfld, rcPrep));
            rcIl.InsertBefore(rcAfterTs, rcIl.Create(OpCodes.Ldarg_0));
            rcIl.InsertBefore(rcAfterTs, rcIl.Create(OpCodes.Ldfld, rcAddRip));
            rcIl.InsertBefore(rcAfterTs, rcIl.Create(OpCodes.Ldnull));
            rcIl.InsertBefore(rcAfterTs, rcIl.Create(OpCodes.Cgt_Un));
            rcIl.InsertBefore(rcAfterTs, rcIl.Create(OpCodes.Ldarg_0));
            rcIl.InsertBefore(rcAfterTs, rcIl.Create(OpCodes.Ldfld, rcRotMat));
            rcIl.InsertBefore(rcAfterTs, rcIl.Create(OpCodes.Call, shouldSkipRc));
            rcIl.InsertBefore(rcAfterTs, rcIl.Create(OpCodes.Brfalse, rcAfterTs));
            rcIl.InsertBefore(rcAfterTs, rcIl.Create(OpCodes.Ret));
            // Redirect `bne.un IL_0010` to our new check start
            foreach (var bi in rcUpd.Body.Instructions)
                if (bi.Operand == rcAfterTs && bi.OpCode == OpCodes.Bne_Un) bi.Operand = rcCheckStart;

            // 6. Throttle SpawnResource.Update (327) safely (full speed during Sleep/Queue/Water/Sprinkler/Rain; 0 Hz paused!)
            var srType32 = module.Types.Single(t => t.FullName == "SpawnResource");
            var srUpd32 = srType32.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var srWaterFld = srType32.Fields.Single(f => f.Name == "waterStored");
            var srQueueFld = srType32.Fields.Single(f => f.Name == "spawnQueue");
            var srPlotFld = srType32.Fields.Single(f => f.Name == "landPlot");
            var srAmbFld = srType32.Fields.Single(f => f.Name == "ambianceDir");
            var srQueueCntRef = srUpd32.Body.Instructions.Select(i => i.Operand as MethodReference).First(r => r != null && r.Name == "get_Count");
            var srFirst = srUpd32.Body.Instructions[0];
            var srIl = srUpd32.Body.GetILProcessor();
            srIl.InsertBefore(srFirst, srIl.Create(OpCodes.Ldarg_0));
            srIl.InsertBefore(srFirst, srIl.Create(OpCodes.Ldarg_0)); srIl.InsertBefore(srFirst, srIl.Create(OpCodes.Ldfld, srWaterFld));
            srIl.InsertBefore(srFirst, srIl.Create(OpCodes.Ldarg_0)); srIl.InsertBefore(srFirst, srIl.Create(OpCodes.Ldfld, srQueueFld));
            srIl.InsertBefore(srFirst, srIl.Create(OpCodes.Callvirt, srQueueCntRef));
            srIl.InsertBefore(srFirst, srIl.Create(OpCodes.Ldarg_0)); srIl.InsertBefore(srFirst, srIl.Create(OpCodes.Ldfld, srPlotFld));
            srIl.InsertBefore(srFirst, srIl.Create(OpCodes.Ldarg_0)); srIl.InsertBefore(srFirst, srIl.Create(OpCodes.Ldfld, srAmbFld));
            srIl.InsertBefore(srFirst, srIl.Create(OpCodes.Call, shouldRunSr));
            srIl.InsertBefore(srFirst, srIl.Create(OpCodes.Brtrue, srFirst));
            srIl.InsertBefore(srFirst, srIl.Create(OpCodes.Ret));
            if (srUpd32.Body.MaxStackSize < 6) srUpd32.Body.MaxStackSize = 6;

            // 7. FireColumn (204): sleep completely when idle (0 Update()/frame), wake on ActivateFire, 4 Hz while erupting!
            var fcType32 = module.Types.Single(t => t.FullName == "FireColumn");
            var fcAwake = fcType32.Methods.Single(m => m.Name == "Awake" && !m.HasParameters);
            var fcFinish = fcType32.Methods.Single(m => m.Name == "FinishDeactivate" && !m.HasParameters);
            var fcActivate = fcType32.Methods.Single(m => m.Name == "ActivateFire" && !m.HasParameters);
            var fcUpd = fcType32.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var unityRef32 = module.AssemblyReferences.First(a => a.Name == "UnityEngine");
            var behTypeRef = new TypeReference("UnityEngine", "Behaviour", module, unityRef32);
            var behSetEnRef = new MethodReference("set_enabled", module.TypeSystem.Void, behTypeRef) { HasThis = true };
            behSetEnRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
            foreach (var fcm in new[] { fcAwake, fcFinish })
            {
                var fcr = fcm.Body.Instructions[fcm.Body.Instructions.Count - 1];
                var fcil = fcm.Body.GetILProcessor();
                var fcs = fcil.Create(OpCodes.Ldarg_0);
                fcil.InsertBefore(fcr, fcs);
                fcil.InsertBefore(fcr, fcil.Create(OpCodes.Ldc_I4_0));
                fcil.InsertBefore(fcr, fcil.Create(OpCodes.Callvirt, behSetEnRef));
                foreach (var bi in fcm.Body.Instructions)
                    if (bi.Operand == fcr) bi.Operand = fcs;
            }
            var fcIsActEn = fcActivate.Body.Instructions.First(i => i.Operand is MethodReference fmr && fmr.Name == "get_isActiveAndEnabled");
            fcIsActEn.OpCode = OpCodes.Call;
            fcIsActEn.Operand = wakeFireCol;
            var fcBrFalse = fcUpd.Body.Instructions.First(i => i.OpCode == OpCodes.Brfalse || i.OpCode == OpCodes.Brfalse_S);
            var fcUpdRet = (Instruction)fcBrFalse.Operand;
            var fcUpdIl = fcUpd.Body.GetILProcessor();
            fcUpdIl.InsertAfter(fcBrFalse, fcUpdIl.Create(OpCodes.Brfalse, fcUpdRet));
            fcUpdIl.InsertAfter(fcBrFalse, fcUpdIl.Create(OpCodes.Call, shouldRunFireCol));

            // 8. Gate RotateObject.Update (165) by distSq < 1225f (35m) / visibility!
            var rotType32 = module.Types.Single(t => t.FullName == "RotateObject");
            var rotUpd32 = rotType32.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var rotFirst = rotUpd32.Body.Instructions[0];
            var rotIl = rotUpd32.Body.GetILProcessor();
            rotIl.InsertBefore(rotFirst, rotIl.Create(OpCodes.Ldarg_0));
            rotIl.InsertBefore(rotFirst, rotIl.Create(OpCodes.Call, shouldSkipRot));
            rotIl.InsertBefore(rotFirst, rotIl.Create(OpCodes.Brfalse, rotFirst));
            rotIl.InsertBefore(rotFirst, rotIl.Create(OpCodes.Ret));

            // 9. Optimize KeepUpright.RegistryFixedUpdate (early-out sleeping/upright, throttle >18m/offscreen to 1/3!)
            var kuType32 = module.Types.Single(t => t.FullName == "KeepUpright");
            var kuFix32 = kuType32.Methods.Single(m => m.Name == "RegistryFixedUpdate" && !m.HasParameters);
            var kuBodyFld = kuType32.Fields.Single(f => f.Name == "body");
            var kuFirst = kuFix32.Body.Instructions[0];
            var kuIl = kuFix32.Body.GetILProcessor();
            kuIl.InsertBefore(kuFirst, kuIl.Create(OpCodes.Ldarg_0));
            kuIl.InsertBefore(kuFirst, kuIl.Create(OpCodes.Ldarg_0));
            kuIl.InsertBefore(kuFirst, kuIl.Create(OpCodes.Ldfld, kuBodyFld));
            kuIl.InsertBefore(kuFirst, kuIl.Create(OpCodes.Call, shouldSkipKu));
            kuIl.InsertBefore(kuFirst, kuIl.Create(OpCodes.Brfalse, kuFirst));
            kuIl.InsertBefore(kuFirst, kuIl.Create(OpCodes.Ret));

            // 10. Dirty-check SlimeDragUpdater.RegistryFixedUpdate (eliminates redundant rb.set_drag PhysX calls!)
            var sduType32 = module.Types.Single(t => t.FullName == "SlimeDragUpdater");
            var sduFix32 = sduType32.Methods.Single(m => m.Name == "RegistryFixedUpdate" && !m.HasParameters);
            var sduVacFld = sduType32.Fields.Single(f => f.Name == "vacuumable");
            var sduBodyFld = sduType32.Fields.Single(f => f.Name == "body");
            var sduDragVac = sduType32.Fields.Single(f => f.Name == "DRAG_VAC");
            var sduDragNorm = sduType32.Fields.Single(f => f.Name == "DRAG_NORM");
            sduFix32.Body.ExceptionHandlers.Clear();
            sduFix32.Body.Variables.Clear();
            sduFix32.Body.Instructions.Clear();
            var sduIl = sduFix32.Body.GetILProcessor();
            sduIl.Append(sduIl.Create(OpCodes.Ldarg_0)); sduIl.Append(sduIl.Create(OpCodes.Ldfld, sduVacFld));
            sduIl.Append(sduIl.Create(OpCodes.Ldarg_0)); sduIl.Append(sduIl.Create(OpCodes.Ldfld, sduBodyFld));
            sduIl.Append(sduIl.Create(OpCodes.Ldsfld, sduDragVac));
            sduIl.Append(sduIl.Create(OpCodes.Ldsfld, sduDragNorm));
            sduIl.Append(sduIl.Create(OpCodes.Call, updSlimeDrag));
            sduIl.Append(sduIl.Create(OpCodes.Ret));

            // 11. Throttle ChickenRandomMove, Reproduce, TotemLinker, FleeThreats to 5-7.5 Hz when >20m or offscreen!
            var crmType32 = module.Types.Single(t => t.FullName == "ChickenRandomMove");
            var crmUpd32 = crmType32.Methods.Single(m => m.Name == "RegistryUpdate" && !m.HasParameters);
            var crmAnimFld = crmType32.Fields.Single(f => f.Name == "animator");
            var crmFirst = crmUpd32.Body.Instructions[0];
            var crmIl = crmUpd32.Body.GetILProcessor();
            crmIl.InsertBefore(crmFirst, crmIl.Create(OpCodes.Ldarg_0));
            crmIl.InsertBefore(crmFirst, crmIl.Create(OpCodes.Ldarg_0));
            crmIl.InsertBefore(crmFirst, crmIl.Create(OpCodes.Ldfld, crmAnimFld));
            crmIl.InsertBefore(crmFirst, crmIl.Create(OpCodes.Call, shouldSkipChk));
            crmIl.InsertBefore(crmFirst, crmIl.Create(OpCodes.Brfalse, crmFirst));
            crmIl.InsertBefore(crmFirst, crmIl.Create(OpCodes.Ret));

            var reproType32 = module.Types.Single(t => t.FullName == "Reproduce");
            var reproUpd32 = reproType32.Methods.Single(m => m.Name == "RegistryUpdate" && !m.HasParameters);
            var rpFirst = reproUpd32.Body.Instructions[0];
            var rpIl = reproUpd32.Body.GetILProcessor();
            rpIl.InsertBefore(rpFirst, rpIl.Create(OpCodes.Ldarg_0));
            rpIl.InsertBefore(rpFirst, rpIl.Create(OpCodes.Ldc_R4, 400f));
            rpIl.InsertBefore(rpFirst, rpIl.Create(OpCodes.Ldc_I4_6));
            rpIl.InsertBefore(rpFirst, rpIl.Create(OpCodes.Call, shouldSkipDist));
            rpIl.InsertBefore(rpFirst, rpIl.Create(OpCodes.Brfalse, rpFirst));
            rpIl.InsertBefore(rpFirst, rpIl.Create(OpCodes.Ret));

            var totemType32 = module.Types.Single(t => t.FullName == "TotemLinker");
            var totemUpd32 = totemType32.Methods.Single(m => m.Name == "RegistryUpdate" && !m.HasParameters);
            var tmFirst = totemUpd32.Body.Instructions[0];
            var tmIl = totemUpd32.Body.GetILProcessor();
            tmIl.InsertBefore(tmFirst, tmIl.Create(OpCodes.Ldarg_0));
            tmIl.InsertBefore(tmFirst, tmIl.Create(OpCodes.Ldc_R4, 400f));
            tmIl.InsertBefore(tmFirst, tmIl.Create(OpCodes.Ldc_I4_5));
            tmIl.InsertBefore(tmFirst, tmIl.Create(OpCodes.Call, shouldSkipDist));
            tmIl.InsertBefore(tmFirst, tmIl.Create(OpCodes.Brfalse, tmFirst));
            tmIl.InsertBefore(tmFirst, tmIl.Create(OpCodes.Ret));

            var fleeType32 = module.Types.Single(t => t.FullName == "FleeThreats");
            var fleeFix32 = fleeType32.Methods.Single(m => m.Name == "RegistryFixedUpdate" && !m.HasParameters);
            var fleeBr0 = fleeFix32.Body.Instructions.First(i => i.OpCode == OpCodes.Brfalse || i.OpCode == OpCodes.Brfalse_S);
            var fleeRet = (Instruction)fleeBr0.Operand;
            var flIl = fleeFix32.Body.GetILProcessor();
            flIl.InsertAfter(fleeBr0, flIl.Create(OpCodes.Brtrue, fleeRet));
            flIl.InsertAfter(fleeBr0, flIl.Create(OpCodes.Call, shouldSkipDist));
            flIl.InsertAfter(fleeBr0, flIl.Create(OpCodes.Ldc_I4_5));
            flIl.InsertAfter(fleeBr0, flIl.Create(OpCodes.Ldc_R4, 400f));
            flIl.InsertAfter(fleeBr0, flIl.Create(OpCodes.Ldarg_0));

            // 12. Throttle SlimenadoMoveSpiral.FixedUpdate Physics.Raycast to 10 Hz!
            var snType32 = module.Types.Single(t => t.FullName == "SlimenadoMoveSpiral");
            var snFix32 = snType32.Methods.Single(m => m.Name == "FixedUpdate" && !m.HasParameters);
            var snNextGndFld = snType32.Fields.Single(f => f.Name == "nextGroundCheck");
            var snLdNext = snFix32.Body.Instructions.First(i => i.OpCode == OpCodes.Ldfld && i.Operand == snNextGndFld);
            var snBlt = snLdNext.Next; // blt.un IL_01b9
            var snRet = (Instruction)snBlt.Operand;
            var snIl = snFix32.Body.GetILProcessor();
            snIl.InsertAfter(snBlt, snIl.Create(OpCodes.Brfalse, snRet));
            snIl.InsertAfter(snBlt, snIl.Create(OpCodes.Call, shouldRunSlimenado));

            // 13. Zero-GC SphereOverlapTrigger.LateUpdate (replace LINQ Enumerable.Where with in-place null strip!)
            var sotType32 = module.Types.Single(t => t.FullName == "SphereOverlapTrigger");
            var sotLate32 = sotType32.Methods.Single(m => m.Name == "LateUpdate" && !m.HasParameters);
            var sotWhere = sotLate32.Body.Instructions.First(i => i.Operand is MethodReference wmr && wmr.Name == "Where");
            var sotColsFld = sotType32.Fields.Single(f => f.Name == "colliders");
            var sotLdCols = sotLate32.Body.Instructions.First(i => i.OpCode == OpCodes.Ldfld && i.Operand == sotColsFld);
            var sotIl = sotLate32.Body.GetILProcessor();
            var sotCur = sotLdCols.Next;
            while (sotCur != null && sotCur != sotWhere)
            {
                var nxt = sotCur.Next;
                sotIl.Remove(sotCur);
                sotCur = nxt;
            }
            sotWhere.OpCode = OpCodes.Call;
            sotWhere.Operand = filterNonNullCols;

            // 14. Zero-GC FirestormActivator.MaybeTriggerNearbyColumns (reusable List + Dict + struct-enumerator Pick!)
            var fsaType32 = module.Types.Single(t => t.FullName == "FirestormActivator");
            var fsaTrig = fsaType32.Methods.Single(m => m.Name == "MaybeTriggerNearbyColumns" && !m.HasParameters);
            int fsaOpt = 0;
            foreach (var ins in fsaTrig.Body.Instructions.ToArray())
            {
                if (ins.OpCode == OpCodes.Newobj && ins.Operand is MethodReference nmr)
                {
                    if (nmr.DeclaringType.FullName.Contains("List`1") && nmr.DeclaringType.FullName.Contains("FireColumn"))
                    {
                        ins.OpCode = OpCodes.Call; ins.Operand = sharedFireList; fsaOpt++;
                    }
                    else if (nmr.DeclaringType.FullName.Contains("Dictionary`2") && nmr.DeclaringType.FullName.Contains("FireColumn"))
                    {
                        ins.OpCode = OpCodes.Call; ins.Operand = sharedFireWeights; fsaOpt++;
                    }
                }
                else if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) && ins.Operand is MethodReference cmr &&
                         cmr.Name == "Pick" && cmr.DeclaringType.FullName == "Randoms")
                {
                    ins.OpCode = OpCodes.Call; ins.Operand = pickFireCol; fsaOpt++;
                }
            }

            Console.WriteLine("Applied v32 40fps-550MHz IL pass (Core2-IdentAwake+PodWake, ZeroGC-ApplyMats, EventGadget-958->0, ResourceCycle-NoJointWake, SpawnRes-2Hz, FireCol-Sleep/4Hz, Rotate35m, KeepUpright, DragDirty, Chicken/Repro/Totem/Flee, Slimenado10Hz, ZeroGC-SphereOverlap+Firestorm=" + fsaOpt + ")");

            // === v33 CONSOLE STABILITY PASS: RanchHouseUI MEM1/CAS Suspend + SleepUntilMorning SafeSave + Watchdog ===
            var onRanchHouseVis = wiiuRt.Methods.Single(m => m.Name == "OnRanchHouseVisibilityChanged");
            var onSleepBegin = wiiuRt.Methods.Single(m => m.Name == "OnSleepBegin");
            var onSleepBeforeSave = wiiuRt.Methods.Single(m => m.Name == "OnSleepBeforeSave");
            var onSleepComplete = wiiuRt.Methods.Single(m => m.Name == "OnSleepComplete");
            var setSleepBypass = wiiuFast.Methods.Single(m => m.Name == "SetSleepBypass");

            var rhType = module.Types.Single(t => t.FullName == "RanchHouseUI");
            var rhOnEn = rhType.Methods.Single(m => m.Name == "OnEnable" && !m.HasParameters);
            var rhOnEnFirst = rhOnEn.Body.Instructions[0];
            var rhEnIl = rhOnEn.Body.GetILProcessor();
            rhEnIl.InsertBefore(rhOnEnFirst, rhEnIl.Create(OpCodes.Ldc_I4_1));
            rhEnIl.InsertBefore(rhOnEnFirst, rhEnIl.Create(OpCodes.Call, onRanchHouseVis));

            var rhOnDis = rhType.Methods.Single(m => m.Name == "OnDisable" && !m.HasParameters);
            var rhDisRet = rhOnDis.Body.Instructions[rhOnDis.Body.Instructions.Count - 1];
            var rhDisIl = rhOnDis.Body.GetILProcessor();
            var rhDisHook = rhDisIl.Create(OpCodes.Ldc_I4_0);
            rhDisIl.InsertBefore(rhDisRet, rhDisHook);
            rhDisIl.InsertBefore(rhDisRet, rhDisIl.Create(OpCodes.Call, onRanchHouseVis));
            rhDisIl.InsertBefore(rhDisRet, rhDisIl.Create(OpCodes.Ldc_I4_0));
            rhDisIl.InsertBefore(rhDisRet, rhDisIl.Create(OpCodes.Call, setSleepBypass));
            foreach (var bi in rhOnDis.Body.Instructions)
                if (bi.Operand == rhDisRet) bi.Operand = rhDisHook;

            var rhSleep = rhType.Methods.Single(m => m.Name == "SleepUntilMorning" && !m.HasParameters);
            var rhSleepLock = rhSleep.Body.Instructions.First(i => i.Operand is MethodReference lm && lm.Name == "LockUntil");
            var rhSlIl = rhSleep.Body.GetILProcessor();
            rhSlIl.InsertAfter(rhSleepLock, rhSlIl.Create(OpCodes.Call, setSleepBypass));
            rhSlIl.InsertAfter(rhSleepLock, rhSlIl.Create(OpCodes.Ldc_I4_1));
            rhSlIl.InsertAfter(rhSleepLock, rhSlIl.Create(OpCodes.Call, onSleepBegin));

            var lodType33 = module.Types.Single(t => t.FullName == "LockOnDeath");
            var lodUpd33 = lodType33.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var asdType33 = module.Types.Single(t => t.FullName == "AutoSaveDirector");
            var asdSaveAllNow = asdType33.Methods.Single(m => m.Name == "SaveAllNow" && !m.HasParameters);
            var saveAndFlushIns = lodUpd33.Body.Instructions.First(i => i.Operand is MethodReference sf && sf.Name == "SaveGameAndFlush");
            var lodIl33 = lodUpd33.Body.GetILProcessor();
            lodIl33.InsertBefore(saveAndFlushIns, lodIl33.Create(OpCodes.Call, onSleepBeforeSave));
            saveAndFlushIns.Operand = asdSaveAllNow;
            lodIl33.InsertAfter(saveAndFlushIns, lodIl33.Create(OpCodes.Pop));

            // Always run SetSleepBypass(false) + OnSleepComplete() when LockOnDeath completes (covers BOTH Sleep & Death!)
            var lodRet33 = lodUpd33.Body.Instructions[lodUpd33.Body.Instructions.Count - 1];
            var lodLastBrfalse = lodUpd33.Body.Instructions.Last(i => i.OpCode == OpCodes.Brfalse || i.OpCode == OpCodes.Brfalse_S);
            var lodDoneLbl = lodIl33.Create(OpCodes.Ldc_I4_0);
            lodIl33.InsertBefore(lodRet33, lodDoneLbl);
            lodIl33.InsertBefore(lodRet33, lodIl33.Create(OpCodes.Call, setSleepBypass));
            lodIl33.InsertBefore(lodRet33, lodIl33.Create(OpCodes.Call, onSleepComplete));
            if (lodLastBrfalse.Operand == lodRet33)
                lodLastBrfalse.Operand = lodDoneLbl;

            // PlayerDeathHandler.OnDeath: enable sleep/death fast-forward watchdog + CAS suspend + bypass!
            var pdhType = module.Types.Single(t => t.FullName == "PlayerDeathHandler");
            var pdhOnDeath = pdhType.Methods.Single(m => m.Name == "OnDeath" && !m.HasParameters);
            var pdhLockCall = pdhOnDeath.Body.Instructions.First(i => i.Operand is MethodReference lm && lm.Name == "LockUntil");
            var pdhIl = pdhOnDeath.Body.GetILProcessor();
            pdhIl.InsertAfter(pdhLockCall, pdhIl.Create(OpCodes.Call, setSleepBypass));
            pdhIl.InsertAfter(pdhLockCall, pdhIl.Create(OpCodes.Ldc_I4_1));
            pdhIl.InsertAfter(pdhLockCall, pdhIl.Create(OpCodes.Call, onSleepBegin));
            Console.WriteLine("Applied v33/v34 Sleep/Death/RanchHouse stability pass (MEM1/CAS suspend, SafeSaveAllNow+GC, Watchdog)");

            // === v34 UNIVERSAL UI 30FPS + CREDITS FIX + QUALITY LOCK + ZERO-GC LEAK KILLERS ===
            var isSpecialCached = wiiuRt.Methods.Single(m => m.Name == "IsSpecialSceneCached");
            var onBaseAwake = wiiuRt.Methods.Single(m => m.Name == "OnBaseUIAwake");
            var onBaseDestroy = wiiuRt.Methods.Single(m => m.Name == "OnBaseUIDestroy");
            var onAchieveAwakeDone = wiiuRt.Methods.Single(m => m.Name == "OnAchievementsAwakeDone");
            var onRancherChatVis = wiiuRt.Methods.Single(m => m.Name == "OnRancherChatVisibilityChanged");
            var onCreditsVis = wiiuRt.Methods.Single(m => m.Name == "OnCreditsVisibilityChanged");
            var prepCreditsLoad = wiiuRt.Methods.Single(m => m.Name == "PrepareCreditsLoad");
            var safeCombineDestroy = wiiuRt.Methods.Single(m => m.Name == "SafeCombineOnDestroy");
            var safeAttachCredits = wiiuRt.Methods.Single(m => m.Name == "SafeAttachCreditsScroll");
            var hasPlotUpgrade = wiiuFast.Methods.Single(m => m.Name == "HasLandPlotUpgrade");
            var shouldRunUnpaused = wiiuFast.Methods.Single(m => m.Name == "ShouldRunUnpaused");
            var shouldRunMapScroll = wiiuFast.Methods.Single(m => m.Name == "ShouldRunMapScroll");
            var clearSceneCaches = wiiuFast.Methods.Single(m => m.Name == "ClearSceneCaches");

            // 1. Lock SRQualitySettings permanently (survives OptionsUI.ResetProfile / SRQualitySettings.ResetProfile!)
            var srSetShadows = srQual.Methods.Single(m => m.Name == "SetShadows" && m.Parameters.Count == 1);
            var sssIl = srSetShadows.Body.GetILProcessor();
            var sssFirst = srSetShadows.Body.Instructions[0];
            sssIl.InsertBefore(sssFirst, sssIl.Create(OpCodes.Ldc_I4_0));
            sssIl.InsertBefore(sssFirst, sssIl.Create(OpCodes.Starg, srSetShadows.Parameters[0]));

            var srSetWater = srQual.Methods.Single(m => m.Name == "SetWaterDetail" && m.Parameters.Count == 1);
            var sswIl = srSetWater.Body.GetILProcessor();
            var sswFirst = srSetWater.Body.Instructions[0];
            sswIl.InsertBefore(sswFirst, sswIl.Create(OpCodes.Ldc_I4_0));
            sswIl.InsertBefore(sswFirst, sswIl.Create(OpCodes.Starg, srSetWater.Parameters[0]));

            ClearMethodToRet(srQual.Methods.Single(m => m.Name == "get_Bloom" && !m.HasParameters));
            ClearMethodToRet(srQual.Methods.Single(m => m.Name == "set_Bloom" && m.Parameters.Count == 1));

            var srCurrSettingsFld = srQual.Fields.Single(f => f.Name == "currSettings");
            var srSettingsType = srQual.NestedTypes.Single(nt => nt.Name == "Settings");
            var srSetShadFld = srSettingsType.Fields.Single(f => f.Name == "shadows");
            var srSetWatFld = srSettingsType.Fields.Single(f => f.Name == "waterDetail");
            var srSetBloomFld = srSettingsType.Fields.Single(f => f.Name == "bloom");
            var srSetAoFld = srSettingsType.Fields.Single(f => f.Name == "ambientOcclusion");
            var srSetAaFld = srSettingsType.Fields.Single(f => f.Name == "antialiasing");
            var updBaseFirst = updBase.Body.Instructions[0];
            var ubfIl = updBase.Body.GetILProcessor();
            foreach (var sfld in new[] { srSetShadFld, srSetWatFld, srSetBloomFld, srSetAoFld, srSetAaFld })
            {
                ubfIl.InsertBefore(updBaseFirst, ubfIl.Create(OpCodes.Ldsfld, srCurrSettingsFld));
                ubfIl.InsertBefore(updBaseFirst, ubfIl.Create(OpCodes.Ldc_I4_0));
                ubfIl.InsertBefore(updBaseFirst, ubfIl.Create(OpCodes.Stfld, sfld));
            }

            // 2. Universal BaseUI RectMask2D + AchievementsUI/PediaUI fullscreen 3D-pause & 57x StatusMask conversion!
            var baseUiType = module.Types.Single(t => t.FullName == "BaseUI");
            var baseAwake = baseUiType.Methods.Single(m => m.Name == "Awake" && !m.HasParameters);
            var baRet = baseAwake.Body.Instructions[baseAwake.Body.Instructions.Count - 1];
            var baIl = baseAwake.Body.GetILProcessor();
            var baHook = baIl.Create(OpCodes.Ldarg_0);
            baIl.InsertBefore(baRet, baHook);
            baIl.InsertBefore(baRet, baIl.Create(OpCodes.Call, onBaseAwake));
            foreach (var bi in baseAwake.Body.Instructions)
                if (bi.Operand == baRet) bi.Operand = baHook;

            var baseDestroy = baseUiType.Methods.Single(m => m.Name == "OnDestroy" && !m.HasParameters);
            var bdRet = baseDestroy.Body.Instructions[baseDestroy.Body.Instructions.Count - 1];
            var bdIl = baseDestroy.Body.GetILProcessor();
            var bdHook = bdIl.Create(OpCodes.Ldarg_0);
            bdIl.InsertBefore(bdRet, bdHook);
            bdIl.InsertBefore(bdRet, bdIl.Create(OpCodes.Call, onBaseDestroy));
            foreach (var bi in baseDestroy.Body.Instructions)
                if (bi.Operand == bdRet) bi.Operand = bdHook;

            var achUiType = module.Types.Single(t => t.FullName == "AchievementsUI");
            var achAwake = achUiType.Methods.Single(m => m.Name == "Awake" && !m.HasParameters);
            var aaRet = achAwake.Body.Instructions[achAwake.Body.Instructions.Count - 1];
            var aaIl = achAwake.Body.GetILProcessor();
            var aaHook = aaIl.Create(OpCodes.Ldarg_0);
            aaIl.InsertBefore(aaRet, aaHook);
            aaIl.InsertBefore(aaRet, aaIl.Create(OpCodes.Call, onAchieveAwakeDone));
            foreach (var bi in achAwake.Body.Instructions)
                if (bi.Operand == aaRet) bi.Operand = aaHook;
            foreach (var eh in achAwake.Body.ExceptionHandlers)
            {
                if (eh.TryEnd == aaRet) eh.TryEnd = aaHook;
                if (eh.HandlerEnd == aaRet) eh.HandlerEnd = aaHook;
            }

            // 3. RancherChatUI null-safe ForceStencilClear + CAS MEM1 suspend
            var rcUiType = module.Types.Single(t => t.FullName == "RancherChatUI");
            var rcFscFld = rcUiType.Fields.Single(f => f.Name == "forceStencilClear");
            foreach (var pair in new[] { Tuple.Create("OnEnable", true), Tuple.Create("OnDisable", false) })
            {
                var rcm = rcUiType.Methods.Single(m => m.Name == pair.Item1 && !m.HasParameters);
                rcm.Body.ExceptionHandlers.Clear();
                rcm.Body.Variables.Clear();
                rcm.Body.Instructions.Clear();
                var rcmIl = rcm.Body.GetILProcessor();
                rcmIl.Append(rcmIl.Create(OpCodes.Ldarg_0));
                rcmIl.Append(rcmIl.Create(OpCodes.Ldfld, rcFscFld));
                rcmIl.Append(rcmIl.Create(pair.Item2 ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
                rcmIl.Append(rcmIl.Create(OpCodes.Call, onRancherChatVis));
                rcmIl.Append(rcmIl.Create(OpCodes.Ret));
            }

            // 4. CreditsUI: 3D/CAS suspend, GC before bundle load, Delegate.Combine onDestroy, null-safe GetCreditsScroll!
            var credType = module.Types.Single(t => t.FullName == "CreditsUI");
            var credEn = credType.Methods.Single(m => m.Name == "OnEnable" && !m.HasParameters);
            var credEnFirst = credEn.Body.Instructions[0];
            var credEnIl = credEn.Body.GetILProcessor();
            credEnIl.InsertBefore(credEnFirst, credEnIl.Create(OpCodes.Ldc_I4_1));
            credEnIl.InsertBefore(credEnFirst, credEnIl.Create(OpCodes.Call, onCreditsVis));

            var credDis = credType.Methods.Single(m => m.Name == "OnDisable" && !m.HasParameters);
            var credDisRet = credDis.Body.Instructions[credDis.Body.Instructions.Count - 1];
            var credDisIl = credDis.Body.GetILProcessor();
            var credDisHook = credDisIl.Create(OpCodes.Ldc_I4_0);
            credDisIl.InsertBefore(credDisRet, credDisHook);
            credDisIl.InsertBefore(credDisRet, credDisIl.Create(OpCodes.Call, onCreditsVis));
            foreach (var bi in credDis.Body.Instructions)
                if (bi.Operand == credDisRet) bi.Operand = credDisHook;

            var credCreate = credType.Methods.Single(m => m.Name == "CreateCreditsScrollPrefab" && !m.HasParameters);
            var credCreateFirst = credCreate.Body.Instructions[0];
            credCreate.Body.GetILProcessor().InsertBefore(credCreateFirst, Instruction.Create(OpCodes.Call, prepCreditsLoad));
            var stOnDestroy = credCreate.Body.Instructions.First(i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference fr && fr.Name == "onDestroy");
            stOnDestroy.OpCode = OpCodes.Call;
            stOnDestroy.Operand = safeCombineDestroy;

            var credGetScroll = credType.Methods.Single(m => m.Name == "GetCreditsScroll" && !m.HasParameters);
            var credGetTf = credGetScroll.Body.Instructions.Select(i => i.Operand as MethodReference).First(r => r != null && r.Name == "get_transform" && r.DeclaringType.Name == "Component");
            credGetScroll.Body.ExceptionHandlers.Clear();
            credGetScroll.Body.Variables.Clear();
            credGetScroll.Body.Instructions.Clear();
            var cgsIl = credGetScroll.Body.GetILProcessor();
            cgsIl.Append(cgsIl.Create(OpCodes.Ldarg_0));
            cgsIl.Append(cgsIl.Create(OpCodes.Call, credCreate));
            cgsIl.Append(cgsIl.Create(OpCodes.Ldarg_0));
            cgsIl.Append(cgsIl.Create(OpCodes.Call, credGetTf));
            cgsIl.Append(cgsIl.Create(OpCodes.Call, safeAttachCredits));
            cgsIl.Append(cgsIl.Create(OpCodes.Ret));

            // 5. Complete scene-switch & quit cache cleanup (PauseMenu, EndGameUI, SaveErrorUI, AutoSaveDirector)
            pmQuit.Body.GetILProcessor().InsertAfter(pmQuit.Body.Instructions[0], Instruction.Create(OpCodes.Call, clearSceneCaches));
            foreach (var exitTarget in new[] {
                Tuple.Create("EndGameUI", "OnOK"),
                Tuple.Create("SaveErrorUI", "Quit"),
                Tuple.Create("AutoSaveDirector", "RevertToMainMenu"),
            })
            {
                var et = module.Types.Single(t => t.FullName == exitTarget.Item1);
                var em = et.Methods.Single(m => m.Name == exitTarget.Item2 && m.HasBody);
                var loadSceneCall = em.Body.Instructions.First(i => i.Operand is MethodReference mr && (mr.Name == "LoadScene" || mr.Name == "LoadSceneAsync"));
                // Insert BEFORE the `"MainMenu"` ldstr preceding LoadScene/LoadSceneAsync so stack stays clean!
                var insPt = loadSceneCall;
                while (insPt.Previous != null && insPt.OpCode != OpCodes.Ldstr)
                    insPt = insPt.Previous;
                var eil = em.Body.GetILProcessor();
                var hookFirst = eil.Create(OpCodes.Call, prepQuit);
                eil.InsertBefore(insPt, hookFirst);
                eil.InsertBefore(insPt, eil.Create(OpCodes.Call, clearSceneCaches));
                foreach (var bi in em.Body.Instructions)
                    if (bi.Operand == insPt) bi.Operand = hookFirst;
            }

            // 6. AutoSaveDirector.ResetProfile -> SaveProfile(true) so NAND quota flushes immediately!
            var asdResetProf = asdType33.Methods.Single(m => m.Name == "ResetProfile" && !m.HasParameters);
            var saveProfCall = asdResetProf.Body.Instructions.First(i => i.Operand is MethodReference mr && mr.Name == "SaveProfile");
            if (saveProfCall.Previous != null && saveProfCall.Previous.OpCode == OpCodes.Ldc_I4_0)
                saveProfCall.Previous.OpCode = OpCodes.Ldc_I4_1;

            // 7. Zero-GC LandPlot.HasUpgrade, cached Levels.isSpecial(), MapScrollRect.Scroll(0,0) early-out!
            var lpType = module.Types.Single(t => t.FullName == "LandPlot");
            var lpUpgradesFld = lpType.Fields.Single(f => f.Name == "upgrades");
            var lpHasUpg = lpType.Methods.Single(m => m.Name == "HasUpgrade" && m.Parameters.Count == 1);
            lpHasUpg.Body.ExceptionHandlers.Clear();
            lpHasUpg.Body.Variables.Clear();
            lpHasUpg.Body.Instructions.Clear();
            var lpuIl = lpHasUpg.Body.GetILProcessor();
            lpuIl.Append(lpuIl.Create(OpCodes.Ldarg_0));
            lpuIl.Append(lpuIl.Create(OpCodes.Ldfld, lpUpgradesFld));
            lpuIl.Append(lpuIl.Create(OpCodes.Ldarg_1));
            lpuIl.Append(lpuIl.Create(OpCodes.Call, hasPlotUpgrade));
            lpuIl.Append(lpuIl.Create(OpCodes.Ret));

            var levelsType = module.Types.Single(t => t.FullName == "Levels");
            var levelsIsSpec = levelsType.Methods.Single(m => m.Name == "isSpecial" && !m.HasParameters);
            levelsIsSpec.Body.ExceptionHandlers.Clear();
            levelsIsSpec.Body.Variables.Clear();
            levelsIsSpec.Body.Instructions.Clear();
            var lisIl = levelsIsSpec.Body.GetILProcessor();
            lisIl.Append(lisIl.Create(OpCodes.Call, isSpecialCached));
            lisIl.Append(lisIl.Create(OpCodes.Ret));

            var msrType = module.Types.Single(t => t.FullName == "MapScrollRect");
            var msrScroll = msrType.Methods.Single(m => m.Name == "Scroll" && m.Parameters.Count == 1);
            var msrFirst = msrScroll.Body.Instructions[0];
            var msrIl = msrScroll.Body.GetILProcessor();
            msrIl.InsertBefore(msrFirst, msrIl.Create(OpCodes.Ldarg_1));
            msrIl.InsertBefore(msrFirst, msrIl.Create(OpCodes.Call, shouldRunMapScroll));
            msrIl.InsertBefore(msrFirst, msrIl.Create(OpCodes.Brtrue, msrFirst));
            msrIl.InsertBefore(msrFirst, msrIl.Create(OpCodes.Ret));

            // 8. Paused-GC early-outs (kills +200-350 KB/s garbage while paused in MapUI/AchievementsUI/PauseMenu!)
            int pausedGuarded = 0;
            foreach (var pt in new[] {
                Tuple.Create("PlortCollector", "Update"),
                Tuple.Create("ReverseGravityZone", "Update"),
                Tuple.Create("ExchangeClockUI", "Update"),
                Tuple.Create("QuicksilverEnergyGeneratorClockUI", "Update"),
            })
            {
                var t = module.Types.FirstOrDefault(x => x.FullName == pt.Item1);
                var m = t?.Methods.FirstOrDefault(x => x.Name == pt.Item2 && !x.HasParameters && x.HasBody);
                if (m != null)
                {
                    var f0 = m.Body.Instructions[0];
                    var il = m.Body.GetILProcessor();
                    il.InsertBefore(f0, il.Create(OpCodes.Call, shouldRunUnpaused));
                    il.InsertBefore(f0, il.Create(OpCodes.Brtrue, f0));
                    il.InsertBefore(f0, il.Create(OpCodes.Ret));
                    pausedGuarded++;
                }
            }
            // v41: Glass Desert & HUD Update/LateUpdate throttles (cuts Glass Desert U1 & U2c with 0 visual regression!)
            // - RadarPanelUI.LateUpdate: 15 Hz unpaused (isolated on its own RadarPanel child Canvas)
            // - TargetingUI.Update: 10 Hz (matches PlayerState.Targeting raycast cadence!)
            // - AdjustMusicOnOasisNearby.Update & FirestormActivator.Update: 6 Hz (multi-second Glass Desert state checks)
            var shouldRunHalf41 = wiiuFast.Methods.Single(m => m.Name == "ShouldRunHalfRateUnpaused");
            int v41Throttled = 0;
            foreach (var t41 in new[] {
                Tuple.Create("RadarPanelUI", "LateUpdate", shouldRunHalf41),
                Tuple.Create("TargetingUI", "Update", shouldRunTargRay),
                Tuple.Create("AdjustMusicOnOasisNearby", "Update", shouldRunFireCol),
                Tuple.Create("FirestormActivator", "Update", shouldRunFireCol),
            })
            {
                var tt = module.Types.FirstOrDefault(x => x.FullName == t41.Item1);
                var mm = tt?.Methods.FirstOrDefault(x => x.Name == t41.Item2 && !x.HasParameters && x.HasBody);
                if (mm != null)
                {
                    var f0 = mm.Body.Instructions[0];
                    var il = mm.Body.GetILProcessor();
                    il.InsertBefore(f0, il.Create(OpCodes.Call, t41.Item3));
                    il.InsertBefore(f0, il.Create(OpCodes.Brtrue, f0));
                    il.InsertBefore(f0, il.Create(OpCodes.Ret));
                    v41Throttled++;
                }
            }
            Console.WriteLine("Applied v34/v41 pass (SRQualityLock, BaseUI+Achievements30fps, RancherChat+CreditsFix, ExitCleanup, ZeroGC-HasUpgrade/Levels/MapScroll, PausedGCGuards=" + pausedGuarded + ", v41Throttled=" + v41Throttled + ")");

            // === v35 REAL WII U 30FPS CPU / PHYSICS / ZERO-GC OVERHAUL PASS ===
            var onPodAwake = wiiuRt.Methods.Single(m => m.Name == "OnTreasurePodAwake");
            var onPodPush = wiiuRt.Methods.Single(m => m.Name == "OnTreasurePodPush");
            var shouldSkipTotemFix = wiiuFast.Methods.Single(m => m.Name == "ShouldSkipTotemFixed");
            var safeSetDoorPos = wiiuFast.Methods.Single(m => m.Name == "SafeSetDoorPosition");
            var shouldRunRadExp = wiiuFast.Methods.Single(m => m.Name == "ShouldRunRadExpand");
            var getRadFixedDt = wiiuFast.Methods.Single(m => m.Name == "GetRadFixedDeltaTime");
            var safeSetUniScale = wiiuFast.Methods.Single(m => m.Name == "SafeSetUniformScale");
            var isColTooSlow = wiiuFast.Methods.Single(m => m.Name == "IsCollisionTooSlow");
            var getSectorsAll = wiiuFast.Methods.Single(m => m.Name == "GetContainingSectorsAll");
            var getRegionsPosAll = wiiuFast.Methods.Single(m => m.Name == "GetContainingRegionsPosAll");
            var getRegionsBoundsAll = wiiuFast.Methods.Single(m => m.Name == "GetContainingRegionsBoundsAll");
            var updExtractorCd = wiiuFast.Methods.Single(m => m.Name == "UpdateExtractorCountdown");
            var shouldSkipModUnp = wiiuFast.Methods.Single(m => m.Name == "ShouldSkipModuloUnpaused");
            var shouldSkipGlint = wiiuFast.Methods.Single(m => m.Name == "ShouldSkipGlintUpdate");
            var shouldRunAmmoUi = wiiuFast.Methods.Single(m => m.Name == "ShouldRunAmmoSlotUI");
            var shouldSkipGordo = wiiuFast.Methods.Single(m => m.Name == "ShouldSkipGordoVisual");
            var sharedSpringList = wiiuFast.Methods.Single(m => m.Name == "GetSharedSpringJointList");
            var sharedUpgradeList = wiiuFast.Methods.Single(m => m.Name == "GetSharedUpgradeList");
            var shouldRunHalfUnp = wiiuFast.Methods.Single(m => m.Name == "ShouldRunHalfRateUnpaused");

            // 1. TreasurePod.Awake() & Push(): register ALL 147 pods in idle-prop sleeper & sleep closed pods (0 Update/frame!)
            var podAwake = podType.Methods.Single(m => m.Name == "Awake" && !m.HasParameters);
            var podAwRet = podAwake.Body.Instructions[podAwake.Body.Instructions.Count - 1];
            var podAwIl = podAwake.Body.GetILProcessor();
            var podAwHook = podAwIl.Create(OpCodes.Ldarg_0);
            podAwIl.InsertBefore(podAwRet, podAwHook);
            podAwIl.InsertBefore(podAwRet, podAwIl.Create(OpCodes.Call, onPodAwake));
            foreach (var bi in podAwake.Body.Instructions)
                if (bi.Operand == podAwRet) bi.Operand = podAwHook;

            var podPush = podType.Methods.Single(m => m.Name == "Push" && m.Parameters.Count == 1);
            var podPushRet = podPush.Body.Instructions[podPush.Body.Instructions.Count - 1];
            var podPushIl = podPush.Body.GetILProcessor();
            var podPushHook = podPushIl.Create(OpCodes.Ldarg_0);
            podPushIl.InsertBefore(podPushRet, podPushHook);
            podPushIl.InsertBefore(podPushRet, podPushIl.Create(OpCodes.Call, onPodPush));
            foreach (var bi in podPush.Body.Instructions)
                if (bi.Operand == podPushRet) bi.Operand = podPushHook;

            // 2. SlimeSubbehaviourPlexer.IsBlocked(): raise cache interval 1.0s -> 1.5s (-33% SphereCasts!)
            var isBlockedM = plexer.Methods.Single(m => m.Name == "IsBlocked" && m.Parameters.Count == 3);
            var nextBlkFld = plexer.Fields.Single(f => f.Name == "nextBlockCheckTime");
            var stNextBlk = isBlockedM.Body.Instructions.First(i => i.OpCode == OpCodes.Stfld && i.Operand == nextBlkFld);
            if (stNextBlk.Previous != null && stNextBlk.Previous.Previous != null && stNextBlk.Previous.Previous.OpCode == OpCodes.Ldc_R4)
                stNextBlk.Previous.Previous.Operand = 1.5f;

            // 3. TotemLinker.RegistryFixedUpdate(): instant null skip + 6 Hz when totemed
            var totemFix35 = totemType32.Methods.Single(m => m.Name == "RegistryFixedUpdate" && !m.HasParameters);
            var totemLinkedFrom = totemType32.Fields.Single(f => f.Name == "linkedFrom");
            var tfFirst = totemFix35.Body.Instructions[0];
            var tfIl = totemFix35.Body.GetILProcessor();
            tfIl.InsertBefore(tfFirst, tfIl.Create(OpCodes.Ldarg_0));
            tfIl.InsertBefore(tfFirst, tfIl.Create(OpCodes.Ldarg_0));
            tfIl.InsertBefore(tfFirst, tfIl.Create(OpCodes.Ldfld, totemLinkedFrom));
            tfIl.InsertBefore(tfFirst, tfIl.Create(OpCodes.Call, shouldSkipTotemFix));
            tfIl.InsertBefore(tfFirst, tfIl.Create(OpCodes.Brfalse, tfFirst));
            tfIl.InsertBefore(tfFirst, tfIl.Create(OpCodes.Ret));

            // 4. SwitchableSlidingDoor.FixedUpdate(): dirty-checked Transform.position write
            var ssdType = module.Types.Single(t => t.FullName == "SwitchableSlidingDoor");
            var ssdFix = ssdType.Methods.Single(m => m.Name == "FixedUpdate" && !m.HasParameters);
            foreach (var ins in ssdFix.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Callvirt && ins.Operand is MethodReference mr &&
                    mr.DeclaringType.FullName == "UnityEngine.Transform" && mr.Name == "set_position")
                {
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = safeSetDoorPos;
                }
            }

            // 5. RadSlimeExpand.FixedUpdate(): 6 Hz throttle + 5x compensated fixedDeltaTime + dirty-checked localScale!
            var radType = module.Types.Single(t => t.FullName == "RadSlimeExpand");
            var radFix = radType.Methods.Single(m => m.Name == "FixedUpdate" && !m.HasParameters);
            foreach (var ins in radFix.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference mr &&
                    mr.DeclaringType.FullName == "UnityEngine.Time" && mr.Name == "get_fixedDeltaTime")
                {
                    ins.Operand = getRadFixedDt;
                }
                else if (ins.OpCode == OpCodes.Callvirt && ins.Operand is MethodReference mr2 &&
                         mr2.DeclaringType.FullName == "UnityEngine.Transform" && mr2.Name == "set_localScale")
                {
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = safeSetUniScale;
                }
            }
            var radFirst = radFix.Body.Instructions[0];
            var radIl = radFix.Body.GetILProcessor();
            radIl.InsertBefore(radFirst, radIl.Create(OpCodes.Ldarg_0));
            radIl.InsertBefore(radFirst, radIl.Create(OpCodes.Call, shouldRunRadExp));
            radIl.InsertBefore(radFirst, radIl.Create(OpCodes.Brtrue, radFirst));
            radIl.InsertBefore(radFirst, radIl.Create(OpCodes.Ret));

            // 6. SlimeAudio & SplatOnImpact ProcessCollisionEnter: early-out before col.contacts alloc (threshold=6.0 -> sqr<30!)
            foreach (var colCls in new[] { "SlimeAudio", "SplatOnImpact" })
            {
                var ct = module.Types.Single(t => t.FullName == colCls);
                var cm = ct.Methods.Single(m => m.Name == "ProcessCollisionEnter" && m.Parameters.Count == 1);
                var cf0 = cm.Body.Instructions[0];
                var cil = cm.Body.GetILProcessor();
                cil.InsertBefore(cf0, cil.Create(OpCodes.Ldarg_1));
                cil.InsertBefore(cf0, cil.Create(OpCodes.Ldc_R4, 30.0f));
                cil.InsertBefore(cf0, cil.Create(OpCodes.Call, isColTooSlow));
                cil.InsertBefore(cf0, cil.Create(OpCodes.Brfalse, cf0));
                cil.InsertBefore(cf0, cil.Create(OpCodes.Ret));
            }

            // 7. SECTR_AudioSystem.IsOccluded(): return false (kills Physics.Raycast + SECTR_Graph.FindShortestPath A* in U2!)
            var saIsOcc = sectrAudio.Methods.Single(m => m.Name == "IsOccluded" && m.Parameters.Count == 2);
            saIsOcc.Body.ExceptionHandlers.Clear();
            saIsOcc.Body.Variables.Clear();
            saIsOcc.Body.Instructions.Clear();
            var sioIl = saIsOcc.Body.GetILProcessor();
            sioIl.Append(sioIl.Create(OpCodes.Ldc_I4_0));
            sioIl.Append(sioIl.Create(OpCodes.Ret));

            // 8. Zero-GC SECTR_Sector.GetContaining & RegionRegistry.GetContaining (eliminates Dictionary.Values alloc!)
            var sectrSectorType = module.Types.Single(t => t.FullName == "SECTR_Sector");
            var ssGetCont = sectrSectorType.Methods.Single(m => m.Name == "GetContaining" && m.Parameters.Count == 3);
            var ssTreesFld = sectrSectorType.Fields.Single(f => f.Name == "sectorsTrees");
            var ssCurrFld = sectrSectorType.Fields.Single(f => f.Name == "currSectorsTree");
            var ssClearRef = ssGetCont.Body.Instructions.Select(i => i.Operand as MethodReference).First(r => r != null && r.Name == "Clear");
            var ssGetColRef = ssGetCont.Body.Instructions.Select(i => i.Operand as MethodReference).First(r => r != null && r.Name == "GetColliding");
            ssGetCont.Body.ExceptionHandlers.Clear();
            ssGetCont.Body.Variables.Clear();
            ssGetCont.Body.Instructions.Clear();
            var ssgIl = ssGetCont.Body.GetILProcessor();
            var ssgElse = ssgIl.Create(OpCodes.Ldsfld, ssCurrFld);
            var ssgRet = ssgIl.Create(OpCodes.Ret);
            ssgIl.Append(ssgIl.Create(OpCodes.Ldarg_0));
            ssgIl.Append(ssgIl.Create(OpCodes.Ldind_Ref));
            ssgIl.Append(ssgIl.Create(OpCodes.Callvirt, ssClearRef));
            ssgIl.Append(ssgIl.Create(OpCodes.Ldarg_2));
            ssgIl.Append(ssgIl.Create(OpCodes.Brfalse, ssgElse));
            ssgIl.Append(ssgIl.Create(OpCodes.Ldsfld, ssTreesFld));
            ssgIl.Append(ssgIl.Create(OpCodes.Ldarg_0));
            ssgIl.Append(ssgIl.Create(OpCodes.Ldarg_1));
            ssgIl.Append(ssgIl.Create(OpCodes.Call, getSectorsAll));
            ssgIl.Append(ssgIl.Create(OpCodes.Ret));
            ssgIl.Append(ssgElse);
            ssgIl.Append(ssgIl.Create(OpCodes.Brfalse, ssgRet));
            ssgIl.Append(ssgIl.Create(OpCodes.Ldsfld, ssCurrFld));
            ssgIl.Append(ssgIl.Create(OpCodes.Ldarg_1));
            ssgIl.Append(ssgIl.Create(OpCodes.Ldarg_0));
            ssgIl.Append(ssgIl.Create(OpCodes.Callvirt, ssGetColRef));
            ssgIl.Append(ssgIl.Create(OpCodes.Pop));
            ssgIl.Append(ssgRet);

            var regRegType = module.Types.Single(t => t.FullName == "MonomiPark.SlimeRancher.Regions.RegionRegistry");
            var rrTreesFld = regRegType.Fields.Single(f => f.Name == "regionsTrees");
            var rrCurrFld = regRegType.Fields.Single(f => f.Name == "currRegionsTree");
            foreach (var rrm in regRegType.Methods.Where(m => m.Name == "GetContaining" && m.Parameters.Count == 3))
            {
                bool isBounds = rrm.Parameters[1].ParameterType.Name == "Bounds";
                var rrClearRef = rrm.Body.Instructions.Select(i => i.Operand as MethodReference).First(r => r != null && r.Name == "Clear");
                var rrGetColRef = rrm.Body.Instructions.Select(i => i.Operand as MethodReference).First(r => r != null && r.Name == "GetColliding");
                rrm.Body.ExceptionHandlers.Clear();
                rrm.Body.Variables.Clear();
                rrm.Body.Instructions.Clear();
                var rrgIl = rrm.Body.GetILProcessor();
                var rrgElse = rrgIl.Create(OpCodes.Ldarg_0);
                var rrgRet = rrgIl.Create(OpCodes.Ret);
                rrgIl.Append(rrgIl.Create(OpCodes.Ldarg_1));
                rrgIl.Append(rrgIl.Create(OpCodes.Ldind_Ref));
                rrgIl.Append(rrgIl.Create(OpCodes.Callvirt, rrClearRef));
                rrgIl.Append(rrgIl.Create(OpCodes.Ldarg_3));
                rrgIl.Append(rrgIl.Create(OpCodes.Brfalse, rrgElse));
                rrgIl.Append(rrgIl.Create(OpCodes.Ldarg_0));
                rrgIl.Append(rrgIl.Create(OpCodes.Ldfld, rrTreesFld));
                rrgIl.Append(rrgIl.Create(OpCodes.Ldarg_1));
                rrgIl.Append(rrgIl.Create(OpCodes.Ldarg_2));
                rrgIl.Append(rrgIl.Create(OpCodes.Call, isBounds ? getRegionsBoundsAll : getRegionsPosAll));
                rrgIl.Append(rrgIl.Create(OpCodes.Ret));
                rrgIl.Append(rrgElse);
                rrgIl.Append(rrgIl.Create(OpCodes.Ldfld, rrCurrFld));
                rrgIl.Append(rrgIl.Create(OpCodes.Brfalse, rrgRet));
                rrgIl.Append(rrgIl.Create(OpCodes.Ldarg_0));
                rrgIl.Append(rrgIl.Create(OpCodes.Ldfld, rrCurrFld));
                rrgIl.Append(rrgIl.Create(OpCodes.Ldarg_2));
                rrgIl.Append(rrgIl.Create(OpCodes.Ldarg_1));
                rrgIl.Append(rrgIl.Create(OpCodes.Callvirt, rrGetColRef));
                rrgIl.Append(rrgIl.Create(OpCodes.Pop));
                rrgIl.Append(rrgRet);
            }

            // 9. Extractor.Update(): dirty-checked 1 Hz countdown text refresh (0 string allocs & 0 Text rebuilds when unchanged!)
            var extType = module.Types.Single(t => t.FullName == "Extractor");
            var extUpd = extType.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var extTextFld = extType.Fields.Single(f => f.Name == "countdownText");
            var extBundleFld = extType.Fields.Single(f => f.Name == "uiBundle");
            var extTimeFld = extType.Fields.Single(f => f.Name == "timeDir");
            var extEndFld = extType.Fields.Single(f => f.Name == "cycleEndTime");
            var extInfIns = extUpd.Body.Instructions.First(i => i.OpCode == OpCodes.Ldc_R8 && double.IsPositiveInfinity((double)i.Operand));
            var extOldStart = extInfIns.Previous.Previous; // ldarg.0 before ldfld cycleEndTime
            var extRet = extUpd.Body.Instructions[extUpd.Body.Instructions.Count - 1];
            var extIl = extUpd.Body.GetILProcessor();
            var extNewStart = extIl.Create(OpCodes.Ldarg_0);
            extIl.InsertBefore(extOldStart, extNewStart);
            extIl.InsertBefore(extOldStart, extIl.Create(OpCodes.Ldarg_0)); extIl.InsertBefore(extOldStart, extIl.Create(OpCodes.Ldfld, extTextFld));
            extIl.InsertBefore(extOldStart, extIl.Create(OpCodes.Ldarg_0)); extIl.InsertBefore(extOldStart, extIl.Create(OpCodes.Ldfld, extBundleFld));
            extIl.InsertBefore(extOldStart, extIl.Create(OpCodes.Ldarg_0)); extIl.InsertBefore(extOldStart, extIl.Create(OpCodes.Ldfld, extTimeFld));
            extIl.InsertBefore(extOldStart, extIl.Create(OpCodes.Ldarg_0)); extIl.InsertBefore(extOldStart, extIl.Create(OpCodes.Ldfld, extEndFld));
            extIl.InsertBefore(extOldStart, extIl.Create(OpCodes.Call, updExtractorCd));
            foreach (var bi in extUpd.Body.Instructions)
                if (bi.Operand == extOldStart) bi.Operand = extNewStart;
            var extCur = extOldStart;
            while (extCur != null && extCur != extRet)
            {
                var nxt = extCur.Next;
                extIl.Remove(extCur);
                extCur = nxt;
            }
            if (extUpd.Body.MaxStackSize < 6) extUpd.Body.MaxStackSize = 6;

            // 10. SiloSlotUI.Update(): 5 Hz throttle (0 when paused!)
            var siloUiType = module.Types.Single(t => t.FullName == "SiloSlotUI");
            var siloUiUpd = siloUiType.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var suFirst = siloUiUpd.Body.Instructions[0];
            var suIl = siloUiUpd.Body.GetILProcessor();
            suIl.InsertBefore(suFirst, suIl.Create(OpCodes.Ldarg_0));
            suIl.InsertBefore(suFirst, suIl.Create(OpCodes.Ldc_I4_6));
            suIl.InsertBefore(suFirst, suIl.Create(OpCodes.Call, shouldSkipModUnp));
            suIl.InsertBefore(suFirst, suIl.Create(OpCodes.Brfalse, suFirst));
            suIl.InsertBefore(suFirst, suIl.Create(OpCodes.Ret));

            // 11. AmmoSlotUI.Update(): 10 Hz throttle + instant wake on slot switch / vac / attack / gadget toggle!
            var ammoUiType = module.Types.Single(t => t.FullName == "AmmoSlotUI");
            var ammoUiUpd = ammoUiType.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var auFirst = ammoUiUpd.Body.Instructions[0];
            var auIl = ammoUiUpd.Body.GetILProcessor();
            auIl.InsertBefore(auFirst, auIl.Create(OpCodes.Call, shouldRunAmmoUi));
            auIl.InsertBefore(auFirst, auIl.Create(OpCodes.Brtrue, auFirst));
            auIl.InsertBefore(auFirst, auIl.Create(OpCodes.Ret));

            // 12. GordoEat.Update(): skip PerlinNoise + localScale when >22m or behind camera!
            var gordoType = module.Types.Single(t => t.FullName == "GordoEat");
            var gordoUpd = gordoType.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var geFirst = gordoUpd.Body.Instructions[0];
            var geIl = gordoUpd.Body.GetILProcessor();
            geIl.InsertBefore(geFirst, geIl.Create(OpCodes.Ldarg_0));
            geIl.InsertBefore(geFirst, geIl.Create(OpCodes.Call, shouldSkipGordo));
            geIl.InsertBefore(geFirst, geIl.Create(OpCodes.Brfalse, geFirst));
            geIl.InsertBefore(geFirst, geIl.Create(OpCodes.Ret));

            // 13. TeleportSource.Update(): 3 Hz throttle + dirty-checked SafeSetActive!
            var tpSrcType = module.Types.Single(t => t.FullName == "TeleportSource");
            var tpSrcUpd = tpSrcType.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            foreach (var ins in tpSrcUpd.Body.Instructions)
            {
                if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) &&
                    ins.Operand is MethodReference mr &&
                    mr.DeclaringType.FullName == "UnityEngine.GameObject" && mr.Name == "SetActive")
                {
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = safeSetActive;
                }
            }
            var tpFirst = tpSrcUpd.Body.Instructions[0];
            var tpIl = tpSrcUpd.Body.GetILProcessor();
            tpIl.InsertBefore(tpFirst, tpIl.Create(OpCodes.Ldarg_0));
            tpIl.InsertBefore(tpFirst, tpIl.Create(OpCodes.Ldc_I4_S, (sbyte)10));
            tpIl.InsertBefore(tpFirst, tpIl.Create(OpCodes.Call, shouldSkipModUnp));
            tpIl.InsertBefore(tpFirst, tpIl.Create(OpCodes.Brfalse, tpFirst));
            tpIl.InsertBefore(tpFirst, tpIl.Create(OpCodes.Ret));

            // 14. TactusStickiness.Update(): early-out when ineligibleGameObjIds.Count == 0!
            var tactType = module.Types.Single(t => t.FullName == "TactusStickiness");
            var tactUpd = tactType.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var tactDictFld = tactType.Fields.Single(f => f.Name == "ineligibleGameObjIds");
            var tactCountRef = new MethodReference("get_Count", module.TypeSystem.Int32, tactDictFld.FieldType) { HasThis = true };
            var tactFirst = tactUpd.Body.Instructions[0];
            var tactIl = tactUpd.Body.GetILProcessor();
            tactIl.InsertBefore(tactFirst, tactIl.Create(OpCodes.Ldarg_0));
            tactIl.InsertBefore(tactFirst, tactIl.Create(OpCodes.Ldfld, tactDictFld));
            tactIl.InsertBefore(tactFirst, tactIl.Create(OpCodes.Callvirt, tactCountRef));
            tactIl.InsertBefore(tactFirst, tactIl.Create(OpCodes.Brtrue, tactFirst));
            tactIl.InsertBefore(tactFirst, tactIl.Create(OpCodes.Ret));

            // 15. GlintController.RegistryUpdate(): 10 Hz throttle + zero-GC in-place null removal (replaces RemoveAll)!
            var glintType = module.Types.Single(t => t.FullName == "GlintController");
            var glintUpd = glintType.Methods.Single(m => m.Name == "RegistryUpdate" && !m.HasParameters);
            var glintsFld = glintType.Fields.Single(f => f.Name == "glints");
            var glintNested = glintType.NestedTypes.Single(nt => nt.Name == "Glint");
            var glintObjFld = glintNested.Fields.Single(f => f.Name == "glintObj");
            var glintRmAll = glintUpd.Body.Instructions.First(i => i.Operand is MethodReference mr && mr.Name == "RemoveAll");
            var glintPopAfter = glintRmAll.Next; // pop
            var glintLdStart = glintRmAll;
            while (glintLdStart != null && !(glintLdStart.OpCode == OpCodes.Ldfld && glintLdStart.Operand == glintsFld))
                glintLdStart = glintLdStart.Previous;
            glintLdStart = glintLdStart.Previous; // ldarg.0 before ldfld glints
            var glintAfterRm = glintPopAfter.Next;
            var glintListType = (GenericInstanceType)glintsFld.FieldType;
            var glintGetCount = new MethodReference("get_Count", module.TypeSystem.Int32, glintListType) { HasThis = true };
            var glintGetItem = new MethodReference("get_Item", glintListType.ElementType.GenericParameters[0], glintListType) { HasThis = true };
            glintGetItem.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
            var glintRemoveAt = new MethodReference("RemoveAt", module.TypeSystem.Void, glintListType) { HasThis = true };
            glintRemoveAt.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
            var glintObjEq = glintType.Methods.Single(m => m.Name == "<RegistryUpdate>m__0").Body.Instructions
                .Select(i => i.Operand as MethodReference).First(r => r != null && r.Name == "op_Equality");
            var vGlintIdx = new VariableDefinition(module.TypeSystem.Int32);
            glintUpd.Body.Variables.Add(vGlintIdx);
            var glIl = glintUpd.Body.GetILProcessor();
            var glLoopStart = glIl.Create(OpCodes.Ldarg_0);
            var glLoopBody = glIl.Create(OpCodes.Ldarg_0);
            var glLoopDec = glIl.Create(OpCodes.Ldloc, vGlintIdx);
            var glLoopCond = glIl.Create(OpCodes.Ldloc, vGlintIdx);
            glIl.InsertBefore(glintLdStart, glLoopStart);
            glIl.InsertBefore(glintLdStart, glIl.Create(OpCodes.Ldfld, glintsFld));
            glIl.InsertBefore(glintLdStart, glIl.Create(OpCodes.Callvirt, glintGetCount));
            glIl.InsertBefore(glintLdStart, glIl.Create(OpCodes.Ldc_I4_1));
            glIl.InsertBefore(glintLdStart, glIl.Create(OpCodes.Sub));
            glIl.InsertBefore(glintLdStart, glIl.Create(OpCodes.Stloc, vGlintIdx));
            glIl.InsertBefore(glintLdStart, glIl.Create(OpCodes.Br, glLoopCond));
            glIl.InsertBefore(glintLdStart, glLoopBody);
            glIl.InsertBefore(glintLdStart, glIl.Create(OpCodes.Ldfld, glintsFld));
            glIl.InsertBefore(glintLdStart, glIl.Create(OpCodes.Ldloc, vGlintIdx));
            glIl.InsertBefore(glintLdStart, glIl.Create(OpCodes.Callvirt, glintGetItem));
            glIl.InsertBefore(glintLdStart, glIl.Create(OpCodes.Ldfld, glintObjFld));
            glIl.InsertBefore(glintLdStart, glIl.Create(OpCodes.Ldnull));
            glIl.InsertBefore(glintLdStart, glIl.Create(OpCodes.Call, glintObjEq));
            glIl.InsertBefore(glintLdStart, glIl.Create(OpCodes.Brfalse, glLoopDec));
            glIl.InsertBefore(glintLdStart, glIl.Create(OpCodes.Ldarg_0));
            glIl.InsertBefore(glintLdStart, glIl.Create(OpCodes.Ldfld, glintsFld));
            glIl.InsertBefore(glintLdStart, glIl.Create(OpCodes.Ldloc, vGlintIdx));
            glIl.InsertBefore(glintLdStart, glIl.Create(OpCodes.Callvirt, glintRemoveAt));
            glIl.InsertBefore(glintLdStart, glLoopDec);
            glIl.InsertBefore(glintLdStart, glIl.Create(OpCodes.Ldc_I4_1));
            glIl.InsertBefore(glintLdStart, glIl.Create(OpCodes.Sub));
            glIl.InsertBefore(glintLdStart, glIl.Create(OpCodes.Stloc, vGlintIdx));
            glIl.InsertBefore(glintLdStart, glLoopCond);
            glIl.InsertBefore(glintLdStart, glIl.Create(OpCodes.Ldc_I4_0));
            glIl.InsertBefore(glintLdStart, glIl.Create(OpCodes.Bge, glLoopBody));
            foreach (var bi in glintUpd.Body.Instructions)
                if (bi.Operand == glintLdStart) bi.Operand = glLoopStart;
            var glCur = glintLdStart;
            while (glCur != null && glCur != glintAfterRm)
            {
                var nxt = glCur.Next;
                glIl.Remove(glCur);
                glCur = nxt;
            }
            var glFirst = glintUpd.Body.Instructions[0];
            glIl.InsertBefore(glFirst, glIl.Create(OpCodes.Ldarg_0));
            glIl.InsertBefore(glFirst, glIl.Create(OpCodes.Call, shouldSkipGlint));
            glIl.InsertBefore(glFirst, glIl.Create(OpCodes.Brfalse, glFirst));
            glIl.InsertBefore(glFirst, glIl.Create(OpCodes.Ret));

            // 16. PlortCollector.Update(): early-out leave to finally when joints.Count == 0 + zero-GC reusable SpringJoint list!
            var pcType = module.Types.Single(t => t.FullName == "PlortCollector");
            var pcUpd = pcType.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var pcJointsFld = pcType.Fields.Single(f => f.Name == "joints");
            var pcCountRef = new MethodReference("get_Count", module.TypeSystem.Int32, pcJointsFld.FieldType) { HasThis = true };
            var pcDoColCall = pcUpd.Body.Instructions.First(i => i.Operand is MethodReference mr && mr.Name == "DoCollection");
            var pcAfterDoCol = pcDoColCall.Next; // IL_001c: ldarg.0 before ldfld joints (RemoveAll)
            var pcRetIns = pcUpd.Body.Instructions[pcUpd.Body.Instructions.Count - 1];
            var pcIl = pcUpd.Body.GetILProcessor();
            var pcCntCheck = pcIl.Create(OpCodes.Ldarg_0);
            pcIl.InsertBefore(pcAfterDoCol, pcCntCheck);
            pcIl.InsertBefore(pcAfterDoCol, pcIl.Create(OpCodes.Ldfld, pcJointsFld));
            pcIl.InsertBefore(pcAfterDoCol, pcIl.Create(OpCodes.Callvirt, pcCountRef));
            pcIl.InsertBefore(pcAfterDoCol, pcIl.Create(OpCodes.Brtrue, pcAfterDoCol));
            pcIl.InsertBefore(pcAfterDoCol, pcIl.Create(OpCodes.Leave, pcRetIns));
            foreach (var bi in pcUpd.Body.Instructions)
                if (bi.Operand == pcAfterDoCol && bi.OpCode == OpCodes.Brfalse) bi.Operand = pcCntCheck;
            var pcNewList = pcUpd.Body.Instructions.First(i => i.OpCode == OpCodes.Newobj &&
                i.Operand is MethodReference nmr && nmr.DeclaringType.FullName.Contains("List`1"));
            pcNewList.OpCode = OpCodes.Call;
            pcNewList.Operand = sharedSpringList;

            // 17. PlayerState.Update(): replace per-frame new List<PlayerState.Upgrade>() with reusable static list!
            var psUpd = psType32.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var psNewUpgList = psUpd.Body.Instructions.First(i => i.OpCode == OpCodes.Newobj &&
                i.Operand is MethodReference nmr && nmr.DeclaringType.FullName.Contains("List`1"));
            psNewUpgList.OpCode = OpCodes.Call;
            psNewUpgList.Operand = sharedUpgradeList;

            // 18. vp_FPInteractManager.LateUpdate & vp_BodyAnimator.LateUpdate: 15 Hz throttle (0 when paused!)
            foreach (var vpCls in new[] { "vp_FPInteractManager", "vp_BodyAnimator" })
            {
                var vt = module.Types.Single(t => t.FullName == vpCls);
                var vm = vt.Methods.Single(m => m.Name == "LateUpdate" && !m.HasParameters);
                var vf0 = vm.Body.Instructions[0];
                var vil = vm.Body.GetILProcessor();
                vil.InsertBefore(vf0, vil.Create(OpCodes.Call, shouldRunHalfUnp));
                vil.InsertBefore(vf0, vil.Create(OpCodes.Brtrue, vf0));
                vil.InsertBefore(vf0, vil.Create(OpCodes.Ret));
            }
            Console.WriteLine("Applied v35 CPU/Physics/ZeroGC pass (PodSleep147, IsBlocked1.5s, Totem6Hz, DoorDirty, Rad6Hz, CollisionsNoContacts, AudioNoOcc, ZeroGC-SECTR/Region/Extractor/Glint/PlortCollector/PlayerState, Silo5Hz, Ammo10Hz, Gordo22m, Teleport3Hz, TactusEmpty, vp15Hz)");

            // === v36 DAY 91 GC-LEAK & CPU PASS (IL-verified against Day 87/91 real Wii U telemetry!) ===
            var liqShouldRmHelper = wiiuFast.Methods.Single(m => m.Name == "LiquidShouldRemoveBody");
            var liqUpdFrHelper = wiiuFast.Methods.Single(m => m.Name == "LiquidUpdateFloatingReactors");
            var zeroGcNullGo = wiiuFast.Methods.Single(m => m.Name == "ZeroGcRemoveNullGameObjects");
            var listContainsUpg = wiiuFast.Methods.Single(m => m.Name == "ListContainsUpgrade");
            var listContainsIdent = wiiuFast.Methods.Single(m => m.Name == "ListContainsIdentId");

            // 1. TrackContainedIdentifiables.IsTrackingIntegrity -> return false (kills 40-150 KB/s AirNet bounce leak & Destroyer.Monitor leak!)
            var tciIsTrack = tciType.Methods.FirstOrDefault(m => m.Name == "IsTrackingIntegrity" && !m.HasParameters && m.HasBody);
            if (tciIsTrack != null)
            {
                tciIsTrack.Body.ExceptionHandlers.Clear();
                tciIsTrack.Body.Variables.Clear();
                tciIsTrack.Body.Instructions.Clear();
                var tiIl = tciIsTrack.Body.GetILProcessor();
                tiIl.Append(tiIl.Create(OpCodes.Ldc_I4_0));
                tiIl.Append(tiIl.Create(OpCodes.Ret));
            }

            // 2. LiquidSource.ShouldRemoveBody & UpdateFloatingReactors -> zero-GC GetComponents(staticList) (kills 30-120 KB/s pond leak!)
            liqShouldRm.Body.ExceptionHandlers.Clear();
            liqShouldRm.Body.Variables.Clear();
            liqShouldRm.Body.Instructions.Clear();
            var lsrmIl = liqShouldRm.Body.GetILProcessor();
            lsrmIl.Append(lsrmIl.Create(OpCodes.Ldarg_1));
            lsrmIl.Append(lsrmIl.Create(OpCodes.Call, liqShouldRmHelper));
            lsrmIl.Append(lsrmIl.Create(OpCodes.Ret));

            liqUpdReact.Body.ExceptionHandlers.Clear();
            liqUpdReact.Body.Variables.Clear();
            liqUpdReact.Body.Instructions.Clear();
            var lurfIl = liqUpdReact.Body.GetILProcessor();
            lurfIl.Append(lurfIl.Create(OpCodes.Ldarg_1));
            lurfIl.Append(lurfIl.Create(OpCodes.Ldarg_2));
            lurfIl.Append(lurfIl.Create(OpCodes.Call, liqUpdFrHelper));
            lurfIl.Append(lurfIl.Create(OpCodes.Ret));

            // 3. SpawnResource.Update: landPlot.Upgrades().Contains(SOIL) -> landPlot.HasUpgrade(SOIL) (kills 30-60 KB/s 30 Hz enum boxing!)
            int srSoilFix = 0;
            var lpType36 = module.Types.Single(t => t.FullName == "LandPlot");
            var lpHasUpg36 = lpType36.Methods.Single(m => m.Name == "HasUpgrade" && m.Parameters.Count == 1);
            var srUpd36 = srType32.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var srInsList = srUpd36.Body.Instructions.ToList();
            for (int si = 0; si < srInsList.Count - 2; si++)
            {
                if (srInsList[si].Operand is MethodReference m1 && m1.Name == "Upgrades" &&
                    srInsList[si + 2].Operand is MethodReference m2 && m2.Name == "Contains")
                {
                    var sril = srUpd36.Body.GetILProcessor();
                    sril.Remove(srInsList[si]);
                    srInsList[si + 2].OpCode = OpCodes.Callvirt;
                    srInsList[si + 2].Operand = lpHasUpg36;
                    srSoilFix++;
                }
            }

            // 4. WeaponVacuum.ConsumeLiquids & ClearLiquids: zero-GC early-out when liquidDict.Count == 0!
            int wvLiqEarly = 0;
            var wvLiqDictFld = wvType.Fields.FirstOrDefault(f => f.Name == "liquidDict");
            if (wvLiqDictFld != null)
            {
                var wvLiqCnt = new MethodReference("get_Count", module.TypeSystem.Int32, wvLiqDictFld.FieldType) { HasThis = true };
                foreach (var mn in new[] { "ConsumeLiquids", "ClearLiquids" })
                {
                    var wm = wvType.Methods.FirstOrDefault(m => m.Name == mn && !m.HasParameters && m.HasBody);
                    if (wm != null)
                    {
                        var wf0 = wm.Body.Instructions[0];
                        var wil = wm.Body.GetILProcessor();
                        wil.InsertBefore(wf0, wil.Create(OpCodes.Ldarg_0));
                        wil.InsertBefore(wf0, wil.Create(OpCodes.Ldfld, wvLiqDictFld));
                        wil.InsertBefore(wf0, wil.Create(OpCodes.Callvirt, wvLiqCnt));
                        wil.InsertBefore(wf0, wil.Create(OpCodes.Brtrue, wf0));
                        wil.InsertBefore(wf0, wil.Create(OpCodes.Ret));
                        wvLiqEarly++;
                    }
                }
            }

            // 5. Replace UnityWorkarounds.SafeRemoveAllNulls<GameObject> (new Predicate<GameObject>()!) -> ZeroGcRemoveNullGameObjects
            int nullSweepFix = 0;
            foreach (var tname in new[] { "DestroyOutsideHoursOfDay", "WeaponVacuum" })
            {
                var nt = module.Types.FirstOrDefault(t => t.FullName == tname);
                if (nt == null) continue;
                foreach (var nm in nt.Methods)
                {
                    if (!nm.HasBody) continue;
                    foreach (var ins in nm.Body.Instructions)
                    {
                        if (ins.OpCode == OpCodes.Call && ins.Operand is GenericInstanceMethod gim &&
                            gim.Name == "SafeRemoveAllNulls" && gim.GenericArguments.Count == 1 &&
                            gim.GenericArguments[0].FullName == "UnityEngine.GameObject")
                        {
                            ins.Operand = zeroGcNullGo;
                            nullSweepFix++;
                        }
                    }
                }
            }

            // 6. Zero-box PlayerState.HasUpgrade & ToyProximityTrigger List<Enum>.Contains!
            int enumContFix = 0;
            var psHasUpg = psType32.Methods.FirstOrDefault(m => m.Name == "HasUpgrade" && m.Parameters.Count == 1 && m.HasBody);
            if (psHasUpg != null)
            {
                foreach (var ins in psHasUpg.Body.Instructions)
                {
                    if (ins.Operand is MethodReference mr && mr.Name == "Contains" && mr.DeclaringType.FullName.Contains("PlayerState/Upgrade"))
                    {
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = listContainsUpg;
                        enumContFix++;
                    }
                }
            }
            var toyTrig = module.Types.FirstOrDefault(t => t.FullName == "ToyProximityTrigger");
            if (toyTrig != null)
            {
                foreach (var tm in toyTrig.Methods)
                {
                    if (!tm.HasBody) continue;
                    foreach (var ins in tm.Body.Instructions)
                    {
                        if (ins.Operand is MethodReference mr && mr.Name == "Contains" && mr.DeclaringType.FullName.Contains("Identifiable/Id"))
                        {
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = listContainsIdent;
                            enumContFix++;
                        }
                    }
                }
            }

            // 7. ActorVortexer.FixedUpdate & ReverseGravityZone.Update: early-out when empty!
            int emptyEarly = 0;
            foreach (var spec in new[] { Tuple.Create("ActorVortexer", "FixedUpdate", "actors"), Tuple.Create("ReverseGravityZone", "Update", "bodies") })
            {
                var et = module.Types.FirstOrDefault(t => t.FullName == spec.Item1);
                var em = et?.Methods.FirstOrDefault(m => m.Name == spec.Item2 && !m.HasParameters && m.HasBody);
                var ef = et?.Fields.FirstOrDefault(f => f.Name == spec.Item3);
                if (em != null && ef != null)
                {
                    var ecnt = new MethodReference("get_Count", module.TypeSystem.Int32, ef.FieldType) { HasThis = true };
                    var ef0 = em.Body.Instructions[0];
                    var eil = em.Body.GetILProcessor();
                    eil.InsertBefore(ef0, eil.Create(OpCodes.Ldarg_0));
                    eil.InsertBefore(ef0, eil.Create(OpCodes.Ldfld, ef));
                    eil.InsertBefore(ef0, eil.Create(OpCodes.Callvirt, ecnt));
                    eil.InsertBefore(ef0, eil.Create(OpCodes.Brtrue, ef0));
                    eil.InsertBefore(ef0, eil.Create(OpCodes.Ret));
                    emptyEarly++;
                }
            }

            // 8. GardenCountdownUI.Update(): 2 Hz throttle + SafeSetActive!
            var gcUiType = module.Types.FirstOrDefault(t => t.FullName == "GardenCountdownUI");
            var gcUiUpd = gcUiType?.Methods.FirstOrDefault(m => m.Name == "Update" && !m.HasParameters && m.HasBody);
            if (gcUiUpd != null)
            {
                foreach (var ins in gcUiUpd.Body.Instructions)
                {
                    if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) &&
                        ins.Operand is MethodReference mr &&
                        mr.DeclaringType.FullName == "UnityEngine.GameObject" && mr.Name == "SetActive")
                    {
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = safeSetActive;
                    }
                }
                var gf0 = gcUiUpd.Body.Instructions[0];
                var gil2 = gcUiUpd.Body.GetILProcessor();
                gil2.InsertBefore(gf0, gil2.Create(OpCodes.Ldarg_0));
                gil2.InsertBefore(gf0, gil2.Create(OpCodes.Ldc_I4_S, (sbyte)15));
                gil2.InsertBefore(gf0, gil2.Create(OpCodes.Call, shouldSkipModUnp));
                gil2.InsertBefore(gf0, gil2.Create(OpCodes.Brfalse, gf0));
                gil2.InsertBefore(gf0, gil2.Create(OpCodes.Ret));
            }
            Console.WriteLine("Applied v36 Day91 ZeroGC/CPU pass (TrackInt=false, LiquidZeroGC, SrSoil=" + srSoilFix + ", WvLiq=" + wvLiqEarly + ", NullSweep=" + nullSweepFix + ", EnumCont=" + enumContFix + ", EmptyEarly=" + emptyEarly + ", GardenUI-2Hz)");

            // === v37 ZERO-STUTTER EVENT-DRIVEN CULLERS + OASIS/POOL ZERO-GC ===
            var regSubtreeCull = wiiuRt.Methods.Single(m => m.Name == "RegisterSubtreeForCullers");
            int regHooks = 0;
            foreach (var cls in new[] { "LandPlot", "Gadget" })
            {
                var rt = module.Types.FirstOrDefault(t => t.FullName == cls);
                var aw = rt?.Methods.FirstOrDefault(m => m.Name == "Awake" && !m.HasParameters && m.HasBody);
                if (aw != null)
                {
                    var awRet = aw.Body.Instructions[aw.Body.Instructions.Count - 1];
                    var awIl = aw.Body.GetILProcessor();
                    var h0 = awIl.Create(OpCodes.Ldarg_0);
                    awIl.InsertBefore(awRet, h0);
                    awIl.InsertBefore(awRet, awIl.Create(OpCodes.Call, regSubtreeCull));
                    foreach (var bi in aw.Body.Instructions)
                        if (bi.Operand == awRet) bi.Operand = h0;
                    foreach (var eh in aw.Body.ExceptionHandlers)
                    {
                        if (eh.TryEnd == awRet) eh.TryEnd = h0;
                        if (eh.HandlerEnd == awRet) eh.HandlerEnd = h0;
                    }
                    regHooks++;
                }
            }

            // SlimeHover.ProcessCollisionEnter: early-out when cancelHover is already true (skips coll.contacts ContactPoint[]!)
            int hoverFix = 0;
            var hoverType = module.Types.FirstOrDefault(t => t.FullName == "SlimeHover");
            var hoverCol = hoverType?.Methods.FirstOrDefault(m => m.Name == "ProcessCollisionEnter" && m.Parameters.Count == 1 && m.HasBody);
            var hoverCancelFld = hoverType?.Fields.FirstOrDefault(f => f.Name == "cancelHover");
            if (hoverCol != null && hoverCancelFld != null)
            {
                var hf0 = hoverCol.Body.Instructions[0];
                var hil = hoverCol.Body.GetILProcessor();
                hil.InsertBefore(hf0, hil.Create(OpCodes.Ldarg_0));
                hil.InsertBefore(hf0, hil.Create(OpCodes.Ldfld, hoverCancelFld));
                hil.InsertBefore(hf0, hil.Create(OpCodes.Brfalse, hf0));
                hil.InsertBefore(hf0, hil.Create(OpCodes.Ret));
                hoverFix++;
            }

            // ObjectPool.Spawn: strip Log.Debug("Ran out of items in pool.", new object[] { ... }) GC allocation!
            int poolLogFix = 0;
            foreach (var spm in objPool.Methods.Where(m => m.Name == "Spawn" && m.HasBody))
            {
                var insList = spm.Body.Instructions.ToList();
                for (int pi = 0; pi < insList.Count; pi++)
                {
                    if (insList[pi].OpCode == OpCodes.Ldstr && (insList[pi].Operand as string) == "Ran out of items in pool.")
                    {
                        // Find the matching Call Log.Debug shortly after
                        int callIdx = -1;
                        for (int pj = pi + 1; pj < Math.Min(insList.Count, pi + 14); pj++)
                        {
                            if (insList[pj].Operand is MethodReference lm && lm.Name == "Debug")
                            {
                                callIdx = pj;
                                break;
                            }
                        }
                        if (callIdx > pi)
                        {
                            for (int pk = pi; pk <= callIdx; pk++)
                            {
                                insList[pk].OpCode = OpCodes.Nop;
                                insList[pk].Operand = null;
                            }
                            poolLogFix++;
                        }
                    }
                }
            }
            Console.WriteLine("Applied v37 ZeroStutter+OasisGC pass (RegSubtree=" + regHooks + ", SlimeHover=" + hoverFix + ", PoolLog=" + poolLogFix + ")");

            // === v38 FAST-LOAD PASS: Silence 199x SECTR_AudioSystem.Play "Global max audio instances exceeded." LogWarning spam ===
            int audioWarnStripped = 0;
            foreach (var sp in sectrAudio.Methods.Where(m => m.Name == "Play" && m.HasBody))
            {
                var pIns = sp.Body.Instructions;
                for (int pi = 0; pi < pIns.Count - 1; pi++)
                {
                    if (pIns[pi].OpCode == OpCodes.Ldstr &&
                        (pIns[pi].Operand as string) == "Global max audio instances exceeded." &&
                        pIns[pi + 1].OpCode == OpCodes.Call &&
                        pIns[pi + 1].Operand is MethodReference wm && wm.Name == "LogWarning")
                    {
                        pIns[pi + 1].OpCode = OpCodes.Pop;
                        pIns[pi + 1].Operand = null;
                        audioWarnStripped++;
                    }
                }
            }
            Console.WriteLine("Applied v38 FastLoad pass (AudioWarnStrip=" + audioWarnStripped + ")");

            // === v39 VAULT 1/3 + MOSS HUNTER ZONE PASS ===
            // 1. Hook PooledSceneParticle.InitParticle() -> WiiUSlimeRuntime.RegisterPooledParticles(this)
            //    Catches all 70+ dynamic Vault 1/3 PS (SpoutMist/SpoutSplash/Teleport/GlowStick/Pollen) & 25 Moss Hunter PS!
            int pspRegFix = 0;
            var regPooledPs = wiiuRt.Methods.Single(m => m.Name == "RegisterPooledParticles");
            var pspType39 = module.Types.FirstOrDefault(t => t.FullName == "PooledSceneParticle");
            var pspInit39 = pspType39?.Methods.FirstOrDefault(m => m.Name == "InitParticle" && !m.HasParameters && m.HasBody);
            if (pspInit39 != null)
            {
                // Insert right after stfld PooledSceneParticle::particle (where SpawnAndPlayFX result is stored!)
                var stPart = pspInit39.Body.Instructions.FirstOrDefault(
                    i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference fr && fr.Name == "particle");
                if (stPart != null)
                {
                    var pspIl39 = pspInit39.Body.GetILProcessor();
                    pspIl39.InsertAfter(stPart, pspIl39.Create(OpCodes.Call, regPooledPs));
                    pspIl39.InsertAfter(stPart, pspIl39.Create(OpCodes.Ldarg_0));
                    pspRegFix++;
                }
            }

            // 2. Replace CameraFacingBillboard.FaceCamera() -> FaceMainCameraCached(this.transform)
            //    Eliminates 100+ Camera.main tag lookups/frame & redundant WeaponCamera OnRenderObject in Vault 1/3!
            int bbFix = 0;
            var faceCamCached = wiiuFast.Methods.Single(m => m.Name == "FaceMainCameraCached");
            var cfbType = module.Types.FirstOrDefault(t => t.FullName == "CameraFacingBillboard");
            var cfbFace = cfbType?.Methods.FirstOrDefault(m => m.Name == "FaceCamera" && !m.HasParameters && m.HasBody);
            if (cfbFace != null)
            {
                cfbFace.Body.ExceptionHandlers.Clear();
                cfbFace.Body.Variables.Clear();
                cfbFace.Body.Instructions.Clear();
                var bbil = cfbFace.Body.GetILProcessor();
                bbil.Append(bbil.Create(OpCodes.Ldarg_0));
                bbil.Append(bbil.Create(OpCodes.Call, compGetTf));
                bbil.Append(bbil.Create(OpCodes.Call, faceCamCached));
                bbil.Append(bbil.Create(OpCodes.Ret));
                bbFix++;
            }

            // 3. Dirty-check SlimeShaders/ShaderOpacityAdjuster.SetOpacity(float, bool)
            //    Kills 99% of per-frame Material.set_shader() rebinds on wild Hunter Slimes/Largos in Moss Blanket!
            int opacFix = 0;
            var skipOpac = wiiuFast.Methods.Single(m => m.Name == "ShouldSkipOpacitySet");
            var ssType = module.Types.FirstOrDefault(t => t.FullName == "SlimeShaders");
            var soaType = ssType?.NestedTypes.FirstOrDefault(t => t.Name == "ShaderOpacityAdjuster");
            var soaSet = soaType?.Methods.FirstOrDefault(m => m.Name == "SetOpacity" && m.Parameters.Count == 2 && m.HasBody);
            if (soaSet != null)
            {
                var sf0 = soaSet.Body.Instructions[0];
                var sil = soaSet.Body.GetILProcessor();
                sil.InsertBefore(sf0, sil.Create(OpCodes.Ldarg_0));
                sil.InsertBefore(sf0, sil.Create(OpCodes.Ldarg_1));
                sil.InsertBefore(sf0, sil.Create(OpCodes.Ldarg_2));
                sil.InsertBefore(sf0, sil.Create(OpCodes.Call, skipOpac));
                sil.InsertBefore(sf0, sil.Create(OpCodes.Brfalse, sf0));
                sil.InsertBefore(sf0, sil.Create(OpCodes.Ret));
                opacFix++;
            }
            Console.WriteLine("Applied v39 Vault+Hunter+Puddle+Pod+Music pass (PooledPsReg=" + pspRegFix + ", Billboard=" + bbFix + ", OpacityDirty=" + opacFix + ")");

            // === v40 WII U GAMEPAD (DRC) LIVE MAP + OPTIONSUI TOGGLE + NO OVERSCAN PASS ===
            var refreshOptLabels = wiiuRt.Methods.Single(m => m.Name == "RefreshOptionsWiiULabels");
            var handleGpMapToggle = wiiuRt.Methods.Single(m => m.Name == "HandleGamepadMapToggle");
            var shouldSkipLocker = wiiuRt.Methods.Single(m => m.Name == "ShouldSkipUIInputLocker");
            var onMapOpened = wiiuRt.Methods.Single(m => m.Name == "OnMapOpened");
            var isGpMapActive = wiiuRt.Methods.Single(m => m.Name == "IsGamepadMapActive");
            var shouldRunMapUnsc = wiiuRt.Methods.Single(m => m.Name == "ShouldRunMapUnscaledTime");
            var shouldRefDrcPlayer = wiiuRt.Methods.Single(m => m.Name == "ShouldRefreshDrcPlayerMarker");
            var updDrcPlayer = wiiuRt.Methods.Single(m => m.Name == "UpdateDrcPlayerMarker");

            // 1. OptionsUI.OnBundlesAvailable(MessageDirector): live-update custom Wii U GamePad Map label on language switch!
            var optBundles = optUi.Methods.Single(m => m.Name == "OnBundlesAvailable" && m.Parameters.Count == 1);
            var obRet = optBundles.Body.Instructions[optBundles.Body.Instructions.Count - 1];
            var obIl = optBundles.Body.GetILProcessor();
            obIl.InsertBefore(obRet, obIl.Create(OpCodes.Ldarg_0));
            obIl.InsertBefore(obRet, obIl.Create(OpCodes.Call, refreshOptLabels));

            // 2. Map.Update(): delegate D-pad toggle to HandleGamepadMapToggle when GamePad Map option is ON (unchanged when OFF!)
            var mapType40 = module.Types.Single(t => t.FullName == "Map");
            var mapUpd40 = mapType40.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var mapUiFld40 = mapType40.Fields.Single(f => f.Name == "mapUI");
            var mapTimeFld40 = mapType40.Fields.Single(f => f.Name == "timeDir");
            var mu0 = mapUpd40.Body.Instructions[0];
            var muIl = mapUpd40.Body.GetILProcessor();
            muIl.InsertBefore(mu0, muIl.Create(OpCodes.Ldarg_0));
            muIl.InsertBefore(mu0, muIl.Create(OpCodes.Ldarg_0));
            muIl.InsertBefore(mu0, muIl.Create(OpCodes.Ldfld, mapUiFld40));
            muIl.InsertBefore(mu0, muIl.Create(OpCodes.Ldarg_0));
            muIl.InsertBefore(mu0, muIl.Create(OpCodes.Ldfld, mapTimeFld40));
            muIl.InsertBefore(mu0, muIl.Create(OpCodes.Call, handleGpMapToggle));
            muIl.InsertBefore(mu0, muIl.Create(OpCodes.Brfalse, mu0));
            muIl.InsertBefore(mu0, muIl.Create(OpCodes.Ret));
            if (mapUpd40.Body.MaxStackSize < 4) mapUpd40.Body.MaxStackSize = 4;

            // 3. UIInputLocker.OnEnable / OnDisable: paired pause bypass ONLY for MapUI when opening on GamePad!
            var lockerType = module.Types.Single(t => t.FullName == "UIInputLocker");
            foreach (var lspec in new[] { Tuple.Create("OnEnable", true), Tuple.Create("OnDisable", false) })
            {
                var lm = lockerType.Methods.Single(m => m.Name == lspec.Item1 && !m.HasParameters);
                var lf0 = lm.Body.Instructions[0];
                var lil40 = lm.Body.GetILProcessor();
                lil40.InsertBefore(lf0, lil40.Create(OpCodes.Ldarg_0));
                lil40.InsertBefore(lf0, lil40.Create(lspec.Item2 ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
                lil40.InsertBefore(lf0, lil40.Create(OpCodes.Call, shouldSkipLocker));
                lil40.InsertBefore(lf0, lil40.Create(OpCodes.Brfalse, lf0));
                lil40.InsertBefore(lf0, lil40.Create(OpCodes.Ret));
            }

            // 4. MapUI.OpenMap(): after RefreshMap() reparents MapMarkers, isolate them to Layer 30 & trigger DRC render!
            var mapOpen40 = mapUiType.Methods.Single(m => m.Name == "OpenMap" && !m.HasParameters);
            var moRet = mapOpen40.Body.Instructions[mapOpen40.Body.Instructions.Count - 1];
            var moIl = mapOpen40.Body.GetILProcessor();
            moIl.InsertBefore(moRet, moIl.Create(OpCodes.Ldarg_0));
            moIl.InsertBefore(moRet, moIl.Create(OpCodes.Call, onMapOpened));

            // 5. MapUI.Update(): in GamePad Map mode, skip BaseUI cancel & stick/bumper polling; instead run 5 Hz live player-marker update!
            var mapUiUpd40 = mapUiType.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var mapObjListFld = mapUiType.Fields.Single(f => f.Name == "mappableObjects");
            var mapMainCoeffFld = mapUiType.Fields.Single(f => f.Name == "mainCoefficients");
            var mapDesCoeffFld = mapUiType.Fields.Single(f => f.Name == "desertCoefficients");
            var mapWMinFld = mapUiType.Fields.Single(f => f.Name == "worldMarkerPositionMin");
            var mapWMaxFld = mapUiType.Fields.Single(f => f.Name == "worldMarkerPositionMax");
            var mapDMinFld = mapUiType.Fields.Single(f => f.Name == "desertMarkerPositionMin");
            var mapDMaxFld = mapUiType.Fields.Single(f => f.Name == "desertMarkerPositionMax");
            var mapMainRotFld = mapUiType.Fields.Single(f => f.Name == "mainRotationAdjustment");
            var mapDesRotFld = mapUiType.Fields.Single(f => f.Name == "desertRotationAdjustment");
            var mapPediaFld = mapUiType.Fields.Single(f => f.Name == "pediaBundle");
            var mapGetClamped = mapUiType.Methods.Single(m => m.Name == "GetMapPosClamped" && m.Parameters.Count == 4);

            var dispOnMapType = module.Types.Single(t => t.FullName == "DisplayOnMap");
            var playerDispType = module.Types.Single(t => t.FullName == "PlayerDisplayOnMap");
            var domRefresh = dispOnMapType.Methods.Single(m => m.Name == "Refresh" && !m.HasParameters);
            var domGetMarker = dispOnMapType.Methods.Single(m => m.Name == "GetMarker" && !m.HasParameters);
            var domGetRegId = dispOnMapType.Methods.Single(m => m.Name == "GetRegionSetId" && !m.HasParameters);
            var domGetPos = dispOnMapType.Methods.Single(m => m.Name == "GetCurrentPosition" && !m.HasParameters);

            var domListType = (GenericInstanceType)mapObjListFld.FieldType;
            var domListCount = new MethodReference("get_Count", module.TypeSystem.Int32, domListType) { HasThis = true };
            var domListItem = new MethodReference("get_Item", domListType.ElementType.GenericParameters[0], domListType) { HasThis = true };
            domListItem.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

            var vMList = new VariableDefinition(domListType);
            var vMCnt = new VariableDefinition(module.TypeSystem.Int32);
            var vMIdx = new VariableDefinition(module.TypeSystem.Int32);
            var vMPdom = new VariableDefinition(playerDispType);
            var vMMarker = new VariableDefinition(domGetMarker.ReturnType);
            var vMReg = new VariableDefinition(domGetRegId.ReturnType);
            var vMCoeff = new VariableDefinition(mapMainCoeffFld.FieldType);
            var vMMin = new VariableDefinition(mapWMinFld.FieldType);
            var vMMax = new VariableDefinition(mapWMaxFld.FieldType);
            var vMRot = new VariableDefinition(module.TypeSystem.Single);
            mapUiUpd40.Body.Variables.Add(vMList);
            mapUiUpd40.Body.Variables.Add(vMCnt);
            mapUiUpd40.Body.Variables.Add(vMIdx);
            mapUiUpd40.Body.Variables.Add(vMPdom);
            mapUiUpd40.Body.Variables.Add(vMMarker);
            mapUiUpd40.Body.Variables.Add(vMReg);
            mapUiUpd40.Body.Variables.Add(vMCoeff);
            mapUiUpd40.Body.Variables.Add(vMMin);
            mapUiUpd40.Body.Variables.Add(vMMax);
            mapUiUpd40.Body.Variables.Add(vMRot);
            mapUiUpd40.Body.InitLocals = true;
            if (mapUiUpd40.Body.MaxStackSize < 8) mapUiUpd40.Body.MaxStackSize = 8;

            var muiOrig = mapUiUpd40.Body.Instructions[0];
            var muiIl = mapUiUpd40.Body.GetILProcessor();
            var lDrcRet = muiIl.Create(OpCodes.Ret);
            var lDoRefresh = muiIl.Create(OpCodes.Ldarg_0);
            var lLoopHead = muiIl.Create(OpCodes.Ldloc, vMIdx);
            var lLoopNext = muiIl.Create(OpCodes.Ldloc, vMIdx);
            var lUseMain = muiIl.Create(OpCodes.Ldarg_0);
            var lCallUpd = muiIl.Create(OpCodes.Ldarg_0);

            // if (!IsGamepadMapActive()) goto muiOrig;
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Call, isGpMapActive));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Brfalse, muiOrig));
            // if (!ShouldRefreshDrcPlayerMarker()) return;
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Call, shouldRefDrcPlayer));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Brtrue, lDoRefresh));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ret));
            // vMList = this.mappableObjects; if (vMList == null) return;
            muiIl.InsertBefore(muiOrig, lDoRefresh);
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldfld, mapObjListFld));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Stloc, vMList));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldloc, vMList));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Brfalse, lDrcRet));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldloc, vMList));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Callvirt, domListCount));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Stloc, vMCnt));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldc_I4_0));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Stloc, vMIdx));
            // loop header: if (vMIdx >= vMCnt) return;
            muiIl.InsertBefore(muiOrig, lLoopHead);
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldloc, vMCnt));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Bge, lDrcRet));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldloc, vMList));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldloc, vMIdx));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Callvirt, domListItem));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Isinst, playerDispType));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Stloc, vMPdom));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldloc, vMPdom));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Brfalse, lLoopNext));
            // Found PlayerDisplayOnMap: Refresh -> GetMarker -> GetRegionSetId -> GetMapPosClamped -> UpdateDrcPlayerMarker -> ret
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldloc, vMPdom));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Callvirt, domRefresh));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldloc, vMPdom));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Callvirt, domGetMarker));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Stloc, vMMarker));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldloc, vMPdom));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Callvirt, domGetRegId));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Stloc, vMReg));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldloc, vMReg));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldc_I4_1));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Bne_Un, lUseMain));
            // Desert coefficients
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldarg_0));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldfld, mapDesCoeffFld));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Stloc, vMCoeff));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldarg_0));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldfld, mapDMinFld));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Stloc, vMMin));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldarg_0));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldfld, mapDMaxFld));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Stloc, vMMax));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldarg_0));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldfld, mapDesRotFld));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Stloc, vMRot));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Br, lCallUpd));
            // Main world coefficients
            muiIl.InsertBefore(muiOrig, lUseMain);
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldfld, mapMainCoeffFld));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Stloc, vMCoeff));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldarg_0));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldfld, mapWMinFld));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Stloc, vMMin));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldarg_0));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldfld, mapWMaxFld));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Stloc, vMMax));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldarg_0));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldfld, mapMainRotFld));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Stloc, vMRot));
            // UpdateDrcPlayerMarker(this, pdom, marker, regId, GetMapPosClamped(pdom.GetCurrentPosition(), coeff, min, max), rotAdj, this.pediaBundle)
            muiIl.InsertBefore(muiOrig, lCallUpd);
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldloc, vMPdom));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldloc, vMMarker));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldloc, vMReg));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldarg_0));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldloc, vMPdom));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Callvirt, domGetPos));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldloc, vMCoeff));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldloc, vMMin));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldloc, vMMax));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Call, mapGetClamped));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldloc, vMRot));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldarg_0));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldfld, mapPediaFld));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Call, updDrcPlayer));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ret));
            // loop next: vMIdx++; goto lLoopHead;
            muiIl.InsertBefore(muiOrig, lLoopNext);
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Ldc_I4_1));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Add));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Stloc, vMIdx));
            muiIl.InsertBefore(muiOrig, muiIl.Create(OpCodes.Br, lLoopHead));
            muiIl.InsertBefore(muiOrig, lDrcRet);

            // 6. UpdateUIMaterialUnscaledTime.Update(): skip on non-render DRC frames (0.00ms on 25/30 frames!)
            var uumType = module.Types.Single(t => t.FullName == "UpdateUIMaterialUnscaledTime");
            var uumUpd = uumType.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
            var uum0 = uumUpd.Body.Instructions[0];
            var uumIl = uumUpd.Body.GetILProcessor();
            uumIl.InsertBefore(uum0, uumIl.Create(OpCodes.Call, shouldRunMapUnsc));
            uumIl.InsertBefore(uum0, uumIl.Create(OpCodes.Brtrue, uum0));
            uumIl.InsertBefore(uum0, uumIl.Create(OpCodes.Ret));

            // 7. InControl.MouseBindingSource.GetValue(Mouse) & ButtonIsPressed(Mouse):
            //    suppress mouse-to-gameplay leakage while GamePad Map is open so touchscreen drags NEVER fire Vacpack or spin TV camera!
            var mbsType = module.Types.Single(t => t.FullName == "InControl.MouseBindingSource");
            var mbsGetVal = mbsType.Methods.Single(m => m.Name == "GetValue" && m.IsStatic && m.Parameters.Count == 1);
            var mgv0 = mbsGetVal.Body.Instructions[0];
            var mgvIl = mbsGetVal.Body.GetILProcessor();
            mgvIl.InsertBefore(mgv0, mgvIl.Create(OpCodes.Call, isGpMapActive));
            mgvIl.InsertBefore(mgv0, mgvIl.Create(OpCodes.Brfalse, mgv0));
            mgvIl.InsertBefore(mgv0, mgvIl.Create(OpCodes.Ldc_R4, 0f));
            mgvIl.InsertBefore(mgv0, mgvIl.Create(OpCodes.Ret));

            var mbsBtn = mbsType.Methods.Single(m => m.Name == "ButtonIsPressed" && m.IsStatic && m.Parameters.Count == 1);
            var mbt0 = mbsBtn.Body.Instructions[0];
            var mbtIl = mbsBtn.Body.GetILProcessor();
            mbtIl.InsertBefore(mbt0, mbtIl.Create(OpCodes.Call, isGpMapActive));
            mbtIl.InsertBefore(mbt0, mbtIl.Create(OpCodes.Brfalse, mbt0));
            mbtIl.InsertBefore(mbt0, mbtIl.Create(OpCodes.Ldc_I4_0));
            mbtIl.InsertBefore(mbt0, mbtIl.Create(OpCodes.Ret));
            Console.WriteLine("Applied v40 GamePad DRC Map + OptionsUI Toggle + NoOverscan + TouchIsolation pass");

            // Hook NewGameUI.Awake(), NewGameUI.Start(), and NewGameUI.PlayNewGame() so Wii U SWKBD
            // ONLY opens when the player clicks/submits gameNameField (never on hover/focus-bounce or during world load!)
            var newGameUi = module.Types.Single(t => t.FullName == "NewGameUI");
            foreach (var mname in new[] { "Awake", "Start" })
            {
                var nm = newGameUi.Methods.Single(m => m.Name == mname && !m.HasParameters);
                var nil = nm.Body.GetILProcessor();
                var nret = nm.Body.Instructions[nm.Body.Instructions.Count - 1];
                nil.InsertBefore(nret, nil.Create(OpCodes.Ldarg_0));
                nil.InsertBefore(nret, nil.Create(OpCodes.Call, installOnNewGame));
            }
            var playNewGame = newGameUi.Methods.Single(m => m.Name == "PlayNewGame" && !m.HasParameters);
            var setInteractableCall = playNewGame.Body.Instructions.First(
                i => i.Operand is MethodReference r && r.Name == "set_interactable");
            var pil = playNewGame.Body.GetILProcessor();
            pil.InsertAfter(setInteractableCall, pil.Create(OpCodes.Call, disableNewGameField));
            pil.InsertAfter(setInteractableCall, pil.Create(OpCodes.Ldarg_0));
            Console.WriteLine("Hooked NewGameUI.Awake/Start/PlayNewGame -> WiiUInputFieldGate (click/A-only SWKBD + kill on Play)");

            // Redirect System.IO.File.Copy / File.Move to managed FileStream copy (Wii U /$SAVE returns Win32 error 50 on File.Copy)
            int fileCopyCnt = 0;
            foreach (var t in AllTypes(module.Types))
            {
                if (t == wiiuFileOps) continue;
                foreach (var m in t.Methods)
                {
                    if (!m.HasBody) continue;
                    foreach (var ins in m.Body.Instructions)
                    {
                        if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference mr &&
                            mr.DeclaringType != null && mr.DeclaringType.FullName == "System.IO.File")
                        {
                            if (mr.Name == "Copy" && mr.Parameters.Count == 2)
                            {
                                ins.Operand = safeCopy2;
                                fileCopyCnt++;
                            }
                            else if (mr.Name == "Copy" && mr.Parameters.Count == 3)
                            {
                                ins.Operand = safeCopy3;
                                fileCopyCnt++;
                            }
                            else if (mr.Name == "Move" && mr.Parameters.Count == 2)
                            {
                                ins.Operand = safeMove2;
                                fileCopyCnt++;
                            }
                        }
                    }
                }
            }
            // Hook FileStorageProvider.Flush() + StoreGameData() + DeleteGameData() -> WiiUFileOps.FlushSaveQuota()
            var fspType = module.Types.FirstOrDefault(t => t.FullName == "FileStorageProvider");
            if (fspType != null)
            {
                var fspFlush = fspType.Methods.FirstOrDefault(m => m.Name == "Flush" && !m.HasParameters);
                if (fspFlush != null && fspFlush.HasBody)
                {
                    fspFlush.Body.Instructions.Clear();
                    var fil = fspFlush.Body.GetILProcessor();
                    fil.Append(fil.Create(OpCodes.Call, flushQuota));
                    fil.Append(fil.Create(OpCodes.Ret));
                }
                var fspSavePath = fspType.Methods.FirstOrDefault(m => m.Name == "SavePath" && !m.HasParameters);
                var fspMoveOld = fspType.Methods.FirstOrDefault(m => m.Name == "MaybeMoveOldData" && !m.HasParameters && m.HasBody);
                if (fspSavePath != null && fspMoveOld != null)
                {
                    fspMoveOld.Body.ExceptionHandlers.Clear();
                    fspMoveOld.Body.Variables.Clear();
                    fspMoveOld.Body.Instructions.Clear();
                    var mil = fspMoveOld.Body.GetILProcessor();
                    mil.Append(mil.Create(OpCodes.Ldarg_0));
                    mil.Append(mil.Create(OpCodes.Call, fspSavePath));
                    mil.Append(mil.Create(OpCodes.Call, seedBundledSaves));
                    mil.Append(mil.Create(OpCodes.Ret));
                }
                foreach (var mn in new[] { "StoreGameData", "DeleteGameData" })
                {
                    var fm = fspType.Methods.FirstOrDefault(m => m.Name == mn && m.HasBody);
                    if (fm != null)
                    {
                        var delIns = fm.Body.Instructions.LastOrDefault(i => i.Operand is MethodReference dm && dm.Name == "Delete");
                        if (delIns != null)
                            fm.Body.GetILProcessor().InsertAfter(delIns, Instruction.Create(OpCodes.Call, flushQuotaThrottled));
                    }
                }
                // Unconditional NAND FlushQuota after batch DeleteGamesData so deletes #2..N are never skipped by throttle!
                var delGames = fspType.Methods.FirstOrDefault(m => m.Name == "DeleteGamesData" && m.HasBody);
                if (delGames != null)
                {
                    var dgRet = delGames.Body.Instructions[delGames.Body.Instructions.Count - 1];
                    var dgIl = delGames.Body.GetILProcessor();
                    var dgFlush = dgIl.Create(OpCodes.Call, flushQuota);
                    dgIl.InsertBefore(dgRet, dgFlush);
                    foreach (var bi in delGames.Body.Instructions)
                        if (bi.Operand == dgRet) bi.Operand = dgFlush;
                    foreach (var eh in delGames.Body.ExceptionHandlers)
                    {
                        if (eh.TryEnd == dgRet) eh.TryEnd = dgFlush;
                        if (eh.HandlerEnd == dgRet) eh.HandlerEnd = dgFlush;
                    }
                }
            }
            Console.WriteLine("Redirected System.IO.File.Copy/Move at " + fileCopyCnt + " site(s) & hooked FileStorageProvider Wii U FlushQuota()");

            // Hook SavedGame.Push(List<ActorDataV05>) + SavedGame.PushActorData() for Wii U late-game OOM protection
            var savedGameType = module.Types.Single(t => t.FullName == "MonomiPark.SlimeRancher.SavedGame");
            var pushActors = savedGameType.Methods.Single(m =>
                m.Name == "Push" && m.Parameters.Count == 1 &&
                m.Parameters[0].ParameterType.FullName.Contains("ActorDataV05"));
            var paFirst = pushActors.Body.Instructions[0];
            var pushActorsIl = pushActors.Body.GetILProcessor();
            pushActorsIl.InsertBefore(paFirst, pushActorsIl.Create(OpCodes.Call, beginActorLoad));
            var pushActorsRet = pushActors.Body.Instructions[pushActors.Body.Instructions.Count - 1];
            var endCall = pushActorsIl.Create(OpCodes.Call, endActorLoad);
            pushActorsIl.InsertBefore(pushActorsRet, endCall);
            foreach (var bi in pushActors.Body.Instructions)
            {
                if (bi.Operand == pushActorsRet) bi.Operand = endCall;
            }
            foreach (var eh in pushActors.Body.ExceptionHandlers)
            {
                if (eh.HandlerEnd == pushActorsRet) eh.HandlerEnd = endCall;
                if (eh.TryEnd == pushActorsRet) eh.TryEnd = endCall;
            }
            var pushActorData = savedGameType.Methods.Single(m => m.Name == "PushActorData" && m.Parameters.Count == 2);
            var padFirst = pushActorData.Body.Instructions[0];
            var padIl = pushActorData.Body.GetILProcessor();
            padIl.InsertBefore(padFirst, padIl.Create(OpCodes.Ldarg_1));
            padIl.InsertBefore(padFirst, padIl.Create(OpCodes.Call, shouldLoadActor));
            padIl.InsertBefore(padFirst, padIl.Create(OpCodes.Brtrue, padFirst));
            padIl.InsertBefore(padFirst, padIl.Create(OpCodes.Ret));
            Console.WriteLine("Hooked SavedGame.Push/PushActorData -> WiiUFileOps distant-wild-actor RAM guard + periodic GC");

            // Hook AutoSaveDirector.BeginSceneSwitch right after OpenLoadingUI() -> WiiUSlimeRuntime.PrepareWorldLoad()
            // AND replace LoadSceneAsync -> WiiUSlimeRuntime.FastLoadWorldScene (2-frame LoadingUI + uninterrupted sync LoadScene!)
            // AND raise passive background SAVE_PERIOD 300s -> 900s (eliminates 2.0s NAND autosave freezes every 5 min; Quit/Sleep/Death still save immediately!)
            var autoSaveDir = module.Types.Single(t => t.FullName == "AutoSaveDirector");
            var beginSwitch = autoSaveDir.Methods.Single(m => m.Name == "BeginSceneSwitch");
            var openLoadCall = beginSwitch.Body.Instructions.First(i => i.Operand is MethodReference r && r.Name == "OpenLoadingUI");
            var bssIl = beginSwitch.Body.GetILProcessor();
            bssIl.InsertAfter(openLoadCall, bssIl.Create(OpCodes.Call, clearSceneCaches));
            bssIl.InsertAfter(openLoadCall, bssIl.Create(OpCodes.Call, prepWorldLoad));
            var loadAsyncCall = beginSwitch.Body.Instructions.First(
                i => i.OpCode == OpCodes.Call && i.Operand is MethodReference r && r.Name == "LoadSceneAsync");
            loadAsyncCall.Operand = fastLoadWorld;
            int autoSavePatched = 0;
            foreach (var mn in new[] { "Awake", "SaveAllNow" })
            {
                var am = autoSaveDir.Methods.FirstOrDefault(m => m.Name == mn && m.HasBody);
                if (am == null) continue;
                foreach (var ins in am.Body.Instructions)
                {
                    if (ins.OpCode == OpCodes.Ldc_R4 && Math.Abs((float)ins.Operand - 300.0f) < 0.1f)
                    {
                        ins.Operand = 900.0f;
                        autoSavePatched++;
                    }
                }
            }
            Console.WriteLine("Hooked AutoSaveDirector.BeginSceneSwitch -> FastLoadWorldScene + SAVE_PERIOD=900s (" + autoSavePatched + " sites)");

            // Replace AddDeviceManager<UnityInputDeviceManager>() in InControl.InputManager.SetupInternal()
            // directly with WiiUInControlDevice.AttachWiiUDevice()!
            // Eliminates unknown "[1]Wii U Pro Controller" ActiveDevice hijack AND ~1s reflection of 140 PC profiles on level0!
            var inputMgr = module.Types.Single(t => t.FullName == "InControl.InputManager");
            var setupInternal = inputMgr.Methods.Single(m => m.Name == "SetupInternal" && !m.HasParameters);
            var addDevMgrIns = setupInternal.Body.Instructions.First(
                i => i.Operand is MethodReference r && r.Name == "AddDeviceManager");
            addDevMgrIns.OpCode = OpCodes.Call;
            addDevMgrIns.Operand = attachDev;
            Console.WriteLine("Replaced InControl.InputManager.SetupInternal AddDeviceManager<UnityInputDeviceManager> -> WiiUInControlDevice.AttachWiiUDevice()");

            // Hook GameContext.Awake() right after DontDestroyOnLoad -> WiiUSlimeRuntime.InstallOn(this.gameObject)
            // AND replace Application.targetFrameRate = 120 -> Enforce30FpsLock() (locked 30 FPS max!)
            var gameCtx = module.Types.Single(t => t.FullName == "GameContext");
            var gcAwake = gameCtx.Methods.Single(m => m.Name == "Awake" && !m.HasParameters);
            var getGo = gcAwake.Body.Instructions
                .Select(i => i.Operand as MethodReference)
                .First(r => r != null && r.Name == "get_gameObject");
            var gil = gcAwake.Body.GetILProcessor();
            var ddol = gcAwake.Body.Instructions.First(i => i.Operand is MethodReference r && r.Name == "DontDestroyOnLoad");
            gil.InsertAfter(ddol, gil.Create(OpCodes.Call, installOn));
            gil.InsertAfter(ddol, gil.Create(OpCodes.Call, getGo));
            gil.InsertAfter(ddol, gil.Create(OpCodes.Ldarg_0));
            var setTfr = gcAwake.Body.Instructions.FirstOrDefault(i => i.Operand is MethodReference r && r.Name == "set_targetFrameRate");
            if (setTfr != null)
            {
                gil.InsertBefore(setTfr, gil.Create(OpCodes.Pop));
                setTfr.OpCode = OpCodes.Call;
                setTfr.Operand = enforce30Fps;
            }
            // Patch OptionsDirector.UpdateVsync() so game options NEVER override Wii U's hardware 30 FPS vSyncCount=2 lock!
            var optDir = module.Types.FirstOrDefault(t => t.FullName == "OptionsDirector");
            var updVsync = optDir?.Methods.FirstOrDefault(m => m.Name == "UpdateVsync" && !m.HasParameters && m.HasBody);
            if (updVsync != null)
            {
                updVsync.Body.ExceptionHandlers.Clear();
                updVsync.Body.Variables.Clear();
                updVsync.Body.Instructions.Clear();
                var vil = updVsync.Body.GetILProcessor();
                vil.Append(vil.Create(OpCodes.Call, enforce30Fps));
                vil.Append(vil.Create(OpCodes.Ret));
            }
            Console.WriteLine("Hooked GameContext.Awake + OptionsDirector.UpdateVsync -> locked 30 FPS (vSyncCount=2)");

            // Redirect Input.anyKeyDown / Input.anyKey -> WiiUInControlDevice
            int anyKeyCnt = 0;
            foreach (var t in AllTypes(module.Types))
            {
                if (t == wiiuDev) continue;
                foreach (var m in t.Methods)
                {
                    if (!m.HasBody) continue;
                    foreach (var ins in m.Body.Instructions)
                    {
                        if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference mr &&
                            mr.DeclaringType.FullName == "UnityEngine.Input" && !mr.HasParameters)
                        {
                            if (mr.Name == "get_anyKeyDown") { ins.Operand = getAnyKeyDown; anyKeyCnt++; }
                            else if (mr.Name == "get_anyKey") { ins.Operand = getAnyKey; anyKeyCnt++; }
                        }
                    }
                }
            }
            Console.WriteLine("Redirected Input.anyKey/anyKeyDown at " + anyKeyCnt + " site(s)");

            // Optional pure-hardware-timer deep CPU diagnostic instrumentation (WIIU_DIAG=1 ONLY — 0 overhead in production!)
            if (Environment.GetEnvironmentVariable("WIIU_DIAG") == "1")
            {
                var srcDiag = helperAsm.MainModule.Types.Single(t => t.FullName == "WiiUPort.WiiUDiag");
                var wiiuDiag = CloneHelperType(module, srcDiag, typeMap, targetTypes);
                var dBegin = wiiuDiag.Methods.Single(m => m.Name == "Begin");
                var dEnd = wiiuDiag.Methods.Single(m => m.Name == "End");
                var dEnd2 = wiiuDiag.Methods.Single(m => m.Name == "End2");
                var dOnFrame = wiiuDiag.Methods.Single(m => m.Name == "OnFrame");

                // Call WiiUDiag.OnFrame() right after WiiU_ProfFrameBegin() at start of WiiUSlimeRuntime.Update() (runs EVERY frame!)
                var rtUpd = wiiuRt.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
                rtUpd.Body.GetILProcessor().InsertAfter(rtUpd.Body.Instructions[0], Instruction.Create(OpCodes.Call, dOnFrame));

                var slotMap = new Dictionary<string, int>
                {
                    { "ActorRegistry.FixedUpdate", 3 },
                    { "ActorRegistry.Update", 4 },
                    { "ActorRegistry.LateUpdate", 5 },
                    { "SlimeSubbehaviourPlexer.RegistryFixedUpdate", 6 },
                    { "SlimeEmotions.RegistryUpdate", 7 },
                    { "SlimeEat.RegistryUpdate", 8 },
                    { "SlimeDragUpdater.RegistryFixedUpdate", 9 },
                    { "SlimeFaceAnimator.RegistryUpdate", 10 },
                    { "SlimeFeral.RegistryUpdate", 11 },
                    { "RubberBoneEffect.LateUpdate", 12 },
                    { "MonomiPark.SlimeRancher.Regions.RegionMember.RegistryUpdate", 13 },
                    { "MonomiPark.SlimeRancher.Regions.RegionRegistry.Update", 14 },
                    { "MonomiPark.SlimeRancher.Regions.RegionLoader.Update", 15 },
                    { "CellDirector.Update", 16 },
                    { "SpawnResource.Update", 17 },
                    { "SpawnSlime.Update", 18 },
                    { "PhaseSiteDirector.Update", 19 },
                    { "vp_FPController.FixedUpdate", 20 },
                    { "vp_FPCamera.LateUpdate", 21 },
                    { "vp_FPWeapon.FixedUpdate", 22 },
                    { "vp_FPInteractManager.LateUpdate", 23 },
                    { "vp_FPInput.Update", 24 },
                    { "WeaponVacuum.FixedUpdate", 25 },
                    { "WeaponVacuum.Update", 26 },
                    { "WeaponVacuum.LateUpdate", 27 },
                    { "EnergyJetpack.FixedUpdate", 28 },
                    { "DynamicBone.Update", 29 },
                    { "DynamicBone.LateUpdate", 30 },
                    { "AmbianceDirector.Update", 31 },
                    { "TimeDirector.Update", 32 },
                    { "SECTR_AudioSystem.LateUpdate", 33 },
                    { "SECTR_RegionSource.Update", 34 },
                    { "SECTR_PropagationSource.Update", 35 },
                    { "SECTR_Chunk.FixedUpdate", 36 },
                    { "SECTRDirector.Update", 37 },
                    { "HudUI.Update", 38 },
                    { "AmmoSlotUI.Update", 39 },
                    { "StatusBar.Update", 40 },
                    { "CrosshairUI.Update", 41 },
                    { "TutorialDirector.Update", 42 },
                    { "EnergyMeter.Update", 43 },
                    { "HealthMeter.Update", 44 },
                    { "TMPro.TextMeshProUGUI.LateUpdate", 45 },
                    { "TMPro.TextMeshPro.LateUpdate", 46 },
                    { "iTween.FixedUpdate", 47 },
                    { "iTween.Update", 48 },
                    { "iTween.LateUpdate", 49 },
                    { "WiiUPort.WiiUFastTween.Update", 50 },
                    { "DeactivateBasedOnGadgetMode.Update", 51 },
                    { "RotateObject.Update", 52 },
                    { "LiquidSource.FixedUpdate", 53 },
                    { "RadarPanelUI.LateUpdate", 54 },
                    { "PlayerState.Update", 55 },
                    { "GadgetDirector.Update", 56 },
                    { "AchievementsDirector.Update", 57 },
                    { "AchievementsDirector.LateUpdate", 58 },
                    { "SECTR_AudioEnvironmentZone.Update", 59 },
                    { "SiloSlotUI.Update", 60 },
                    { "GardenCountdownUI.Update", 61 },
                    { "TrackContainedIdentifiables.LateUpdate", 62 },
                    { "PlortCollector.Update", 63 },
                };

                int diagWrapped = 0;
                foreach (var t in AllTypes(module.Types))
                {
                    if (t.Namespace == "WiiUPort" && t.Name != "WiiUFastTween") continue;
                    if (t.HasGenericParameters || (t.DeclaringType != null && t.DeclaringType.HasGenericParameters)) continue;
                    foreach (var m in t.Methods)
                    {
                        if (!m.HasBody || m.HasParameters || m.IsStatic || m.ReturnType.FullName != "System.Void") continue;
                        if (m.Body.HasExceptionHandlers) continue; // Keep EH-bearing methods untouched for 100% AOT safety!
                        int totSlot = -1;
                        if (m.Name == "FixedUpdate") totSlot = 0;
                        else if (m.Name == "Update") totSlot = 1;
                        else if (m.Name == "LateUpdate") totSlot = 2;

                        string key = t.FullName + "." + m.Name;
                        int specSlot;
                        bool hasSpec = slotMap.TryGetValue(key, out specSlot);
                        if (!hasSpec) continue; // Wrap ONLY the 60 concrete hot methods (zero generic/trampoline bloat!)

                        // Expand short branches so inserting prologue/epilogue can never overflow sbyte offsets!
                        foreach (var ins in m.Body.Instructions)
                        {
                            if (ins.OpCode == OpCodes.Br_S) ins.OpCode = OpCodes.Br;
                            else if (ins.OpCode == OpCodes.Brfalse_S) ins.OpCode = OpCodes.Brfalse;
                            else if (ins.OpCode == OpCodes.Brtrue_S) ins.OpCode = OpCodes.Brtrue;
                            else if (ins.OpCode == OpCodes.Beq_S) ins.OpCode = OpCodes.Beq;
                            else if (ins.OpCode == OpCodes.Bge_S) ins.OpCode = OpCodes.Bge;
                            else if (ins.OpCode == OpCodes.Bgt_S) ins.OpCode = OpCodes.Bgt;
                            else if (ins.OpCode == OpCodes.Ble_S) ins.OpCode = OpCodes.Ble;
                            else if (ins.OpCode == OpCodes.Blt_S) ins.OpCode = OpCodes.Blt;
                            else if (ins.OpCode == OpCodes.Bne_Un_S) ins.OpCode = OpCodes.Bne_Un;
                            else if (ins.OpCode == OpCodes.Bge_Un_S) ins.OpCode = OpCodes.Bge_Un;
                            else if (ins.OpCode == OpCodes.Bgt_Un_S) ins.OpCode = OpCodes.Bgt_Un;
                            else if (ins.OpCode == OpCodes.Ble_Un_S) ins.OpCode = OpCodes.Ble_Un;
                            else if (ins.OpCode == OpCodes.Blt_Un_S) ins.OpCode = OpCodes.Blt_Un;
                            else if (ins.OpCode == OpCodes.Leave_S) ins.OpCode = OpCodes.Leave;
                        }

                        var vT0 = new VariableDefinition(module.TypeSystem.Int64);
                        m.Body.Variables.Add(vT0);
                        m.Body.InitLocals = true;
                        if (m.Body.MaxStackSize < 4) m.Body.MaxStackSize = 4;
                        var dil = m.Body.GetILProcessor();

                        // Prologue (preserve any EH TryStart pointing to original first instruction)
                        var origFirst = m.Body.Instructions[0];
                        dil.InsertBefore(origFirst, dil.Create(OpCodes.Call, dBegin));
                        dil.InsertBefore(origFirst, dil.Create(OpCodes.Stloc, vT0));

                        // Epilogue before EVERY ret instruction, redirecting branches & EH ends cleanly
                        var rets = m.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToArray();
                        foreach (var retIns in rets)
                        {
                            Instruction epFirst;
                            if (totSlot >= 0 && hasSpec)
                            {
                                epFirst = dil.Create(OpCodes.Ldc_I4, totSlot);
                                dil.InsertBefore(retIns, epFirst);
                                dil.InsertBefore(retIns, dil.Create(OpCodes.Ldc_I4, specSlot));
                                dil.InsertBefore(retIns, dil.Create(OpCodes.Ldloc, vT0));
                                dil.InsertBefore(retIns, dil.Create(OpCodes.Call, dEnd2));
                            }
                            else
                            {
                                int sId = hasSpec ? specSlot : totSlot;
                                epFirst = dil.Create(OpCodes.Ldc_I4, sId);
                                dil.InsertBefore(retIns, epFirst);
                                dil.InsertBefore(retIns, dil.Create(OpCodes.Ldloc, vT0));
                                dil.InsertBefore(retIns, dil.Create(OpCodes.Call, dEnd));
                            }
                            foreach (var bi in m.Body.Instructions)
                            {
                                if (bi.Operand == retIns) bi.Operand = epFirst;
                                else if (bi.Operand is Instruction[] sw)
                                {
                                    for (int si = 0; si < sw.Length; si++)
                                        if (sw[si] == retIns) sw[si] = epFirst;
                                }
                            }
                            foreach (var eh in m.Body.ExceptionHandlers)
                            {
                                if (eh.TryEnd == retIns) eh.TryEnd = epFirst;
                                if (eh.HandlerEnd == retIns) eh.HandlerEnd = epFirst;
                                if (eh.FilterStart == retIns) eh.FilterStart = epFirst;
                            }
                        }
                        diagWrapped++;
                    }
                }
                Console.WriteLine("WIIU_DIAG=1: wrapped " + diagWrapped + " C# methods with pure-hardware-timer profiler!");
            }
        }

        int mkdirCnt = FixCreateDirectory(assembly);
        int procCnt = RedirectProcessorCount(assembly);
        int rtMipCnt = DisableRenderTextureMips(assembly);
        int gvirtCnt = DevirtualizeGenericVirtualCalls(assembly);
        Console.WriteLine($"Universal Wii U fixes: mkdir={mkdirCnt}, procCount={procCnt}, rtMip={rtMipCnt}, genericVirt={gvirtCnt}");

        assembly.Write(outPath);
        Console.WriteLine("Wrote " + outPath);
        return 0;
    }
}
