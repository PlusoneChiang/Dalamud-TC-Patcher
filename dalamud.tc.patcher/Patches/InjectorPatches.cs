// PATCHER：套件產製時定位與修改 DLL；另一部分是編譯後寫入 DLL 的實際執行邏輯。
#if PATCHER
using Dalamud.Tc.Patcher.Patching;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace Dalamud.Tc.Patcher.Patches;

/// <summary>定位 Injector 的 VEH 設定與函式入口解析掛載點。</summary>
internal static class InjectorPatches
{
    public static void Apply(RuleEditor editor)
    {
        var method = editor.Method("Dalamud.Injector.EntryPoint", "ExtractAndInitializeStartInfoFromArguments", 2);
        var helper = editor.Helper("Dalamud.Tc.Rules.InjectorRules", "ShouldEnableVeh");
        ReplaceVehAssignment(method, helper);
        ReplaceExportLookup(editor);
    }

    internal static void ReplaceExportLookup(RuleEditor editor)
    {
        var injector = editor.Type("Dalamud.Injector.Injector");
        var constructor = editor.Method(injector, ".ctor", 2);
        var getOffset = editor.Method(injector, "GetExportedFunctionOffset", 2);
        var targetProcess = injector.Fields.Single(field => field.Name == "targetProcess");
        var resolve = editor.Helper("Dalamud.Tc.Rules.InjectorRules", "ResolveRemoteExportOffset", 3);

        constructor.Body.SimplifyMacros();
        var instructions = constructor.Body.Instructions;
        var readExports = instructions.Single(i => i.Operand is MethodReference method
            && method.DeclaringType.FullName == "PeNet.PeFile" && method.Name == "get_ExportedFunctions");
        var storeExports = readExports.Next;
        var openFile = readExports.Previous;
        VariableDefinition? fileVariable = null;
        if (openFile.OpCode == OpCodes.Ldloc && openFile.Operand is VariableDefinition local
            && openFile.Previous.OpCode == OpCodes.Stloc && openFile.Previous.Operand == local)
        {
            fileVariable = local;
            openFile = openFile.Previous.Previous;
        }

        var getFileName = openFile.Previous;
        RuleEditor.Require(storeExports.OpCode == OpCodes.Stloc && openFile.OpCode == OpCodes.Newobj
            && openFile.Operand is MethodReference fileConstructor && fileConstructor.DeclaringType.FullName == "PeNet.PeFile"
            && getFileName.Operand is MethodReference fileName && fileName.Name == "get_FileName"
            && getFileName.Previous.OpCode == OpCodes.Ldloc,
            "The Injector PE export lookup has changed.");
        var exportsVariable = (VariableDefinition)storeExports.Operand;

        foreach (var name in new[] { "SetupLoadLibrary", "SetupGetProcAddress" })
        {
            var setup = editor.Method(injector, name, 2);
            var callSetup = instructions.Single(i => i.Operand is MethodReference method
                && method.DeclaringType.FullName == injector.FullName && method.Name == name);
            RuleEditor.Require(callSetup.Previous.OpCode == OpCodes.Ldloc && callSetup.Previous.Operand == exportsVariable,
                $"The {name} constructor call has changed.");
            Clear(callSetup.Previous);
            setup.Body.SimplifyMacros();

            var offsetCalls = setup.Body.Instructions.Where(i => i.Operand is MethodReference method
                && method.DeclaringType.FullName == injector.FullName && method.Name == getOffset.Name).ToArray();
            RuleEditor.Require(offsetCalls.Length == 2, $"The {name} export lookups have changed.");
            foreach (var call in offsetCalls)
            {
                var argument = call.Previous.Previous;
                RuleEditor.Require(call.Previous.OpCode == OpCodes.Ldstr && argument.OpCode == OpCodes.Ldarg
                    && argument.Operand == setup.Parameters[1], $"The {name} export lookup arguments have changed.");
                argument.Operand = setup.Parameters[0];
                call.Operand = getOffset;
                if (call.Next.OpCode == OpCodes.Stloc && call.Next.Operand is VariableDefinition offset)
                    offset.VariableType = resolve.ReturnType;
                else
                    RuleEditor.Require(call.Next.OpCode == OpCodes.Conv_I, $"The {name} offset calculation has changed.");
            }

            RuleEditor.Require(!setup.Body.Instructions.Any(i => i.Operand == setup.Parameters[1]),
                $"The {name} still reads disk exports.");
            setup.Parameters.RemoveAt(1);
            callSetup.Operand = setup;
        }

        for (var instruction = getFileName.Previous; instruction != storeExports.Next; instruction = instruction.Next)
            Clear(instruction);
        if (fileVariable is not null)
            constructor.Body.Variables.Remove(fileVariable);
        constructor.Body.Variables.Remove(exportsVariable);

        getOffset.Parameters[0].ParameterType = resolve.Parameters[1].ParameterType;
        getOffset.Parameters[0].Name = "targetKernel32";
        getOffset.ReturnType = resolve.ReturnType;
        getOffset.Body = new MethodBody(getOffset);
        var il = getOffset.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, targetProcess);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call, resolve);
        il.Emit(OpCodes.Ret);
    }

    private static void Clear(Instruction instruction)
    {
        instruction.OpCode = OpCodes.Nop;
        instruction.Operand = null;
    }

    private static void ReplaceVehAssignment(MethodDefinition method, MethodReference helper)
    {
        RuleEditor.Require(method.HasBody && method.Parameters.Count == 2, "Injector 啟動參數方法簽章已變更。");
        var vehicleSetter = method.Body.Instructions.SingleOrDefault(x => x.OpCode == OpCodes.Callvirt && x.Operand is MethodReference reference && reference.Name == "set_BootVehEnabled")
            ?? throw new InvalidDataException("找不到 BootVehEnabled 設定位置。");
        var enabled = vehicleSetter.Previous;
        RuleEditor.Require(enabled?.OpCode == OpCodes.Ldc_I4_1 && enabled.Previous?.OpCode == OpCodes.Ldarg_0,
            "BootVehEnabled 的預設值結構已變更。");
        var platformStore = method.Body.Instructions.SingleOrDefault(x => x.OpCode == OpCodes.Callvirt && x.Operand is MethodReference reference && reference.Name == "set_Platform")
            ?? throw new InvalidDataException("找不到 Injector 平台設定位置。");
        var platform = platformStore.Previous ?? throw new InvalidDataException("找不到 Injector 平台本地變數。");
        RuleEditor.Require(platform.OpCode.Code is Code.Ldloc or Code.Ldloc_S,
            "Injector 平台本地變數結構已變更。");

        enabled!.OpCode = platform.OpCode;
        enabled.Operand = platform.Operand;
        var il = method.Body.GetILProcessor();
        var contains = method.Body.Instructions.FirstOrDefault(x => x.OpCode == OpCodes.Callvirt && x.Operand is MethodReference reference && reference.Name == "Contains" && reference.DeclaringType.FullName == "System.Collections.Generic.List`1<System.String>")?.Operand as MethodReference
            ?? throw new InvalidDataException("找不到 Injector 參數 Contains 呼叫。");
        il.InsertAfter(enabled, il.Create(OpCodes.Ldarg_1));
        il.InsertAfter(enabled.Next!, il.Create(OpCodes.Ldstr, "--veh"));
        il.InsertAfter(enabled.Next!.Next!, il.Create(OpCodes.Callvirt, contains));
        il.InsertAfter(enabled.Next!.Next!.Next!, il.Create(OpCodes.Call, helper));
    }
}
#else
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace Dalamud.Tc.Rules
{
    /// <summary>
    /// 讓非 Windows 平台沿用原本的 --veh 顯式開關。
    /// </summary>
    public static class InjectorRules
    {
        public static bool ShouldEnableVeh(OSPlatform platform, bool requested) =>
            platform == OSPlatform.Windows || requested;

        public static nint ResolveRemoteExportOffset(Process target, ProcessModule targetKernel32, string name)
        {
            using var self = Process.GetCurrentProcess();
            if (GetProcessMachine(self) != GetProcessMachine(target))
                throw new InvalidOperationException("The Injector and game use different process architectures.");

            var modules = self.Modules.Cast<ProcessModule>();
            var kernel32 = modules.SingleOrDefault(module =>
                string.Equals(module.ModuleName, "kernel32.dll", StringComparison.OrdinalIgnoreCase));
            if (kernel32 is null || !NativeLibrary.TryGetExport(kernel32.BaseAddress, name, out var address))
                throw new MissingMethodException("kernel32.dll", name);

            var owner = modules.SingleOrDefault(module => ContainsAddress(module, address))
                ?? throw new InvalidOperationException($"Cannot identify the module that owns {name}.");
            var targetOwner = owner == kernel32
                ? targetKernel32
                : target.Modules.Cast<ProcessModule>().SingleOrDefault(module =>
                    string.Equals(module.ModuleName, owner.ModuleName, StringComparison.OrdinalIgnoreCase));
            if (targetOwner is null || targetOwner.ModuleMemorySize != owner.ModuleMemorySize
                || !string.Equals(targetOwner.FileName, owner.FileName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"The game does not have the same {owner.ModuleName} image for {name}.");

            // The upstream setup adds the game's kernel32 base, including for forwarded exports.
            return (targetOwner.BaseAddress - targetKernel32.BaseAddress) + (address - owner.BaseAddress);
        }

        private static bool ContainsAddress(ProcessModule module, nint address) =>
            address >= module.BaseAddress && address - module.BaseAddress < module.ModuleMemorySize;

        private static ushort GetProcessMachine(Process process)
        {
            if (IsWow64Process2(process.Handle, out var guestMachine, out var nativeMachine) == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not determine the process architecture.");

            return guestMachine == 0 ? nativeMachine : guestMachine;
        }

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern int IsWow64Process2(nint process, out ushort processMachine, out ushort nativeMachine);
    }
}
#endif
