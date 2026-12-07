using Dalamud.Tc.Patcher.Patches;
using Dalamud.Tc.Patcher.Patching;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;

namespace Dalamud.Tc.Patcher.Tests;

public sealed class InjectorPatchTests
{
    [Fact]
    public void ExportLookup_UsesLoadedModulesAndKeepsPointerSizedOffsets()
    {
        var pack = ReferenceAssemblyBuilder.FindNet9ReferencePack();
        var original = RuleCompiler.Compile(new Dictionary<string, string> { ["Injector.cs"] = """
            using System;
            using System.Diagnostics;
            namespace PeNet
            {
                public sealed class PeFile(string path)
                {
                    public uint[] ExportedFunctions => [checked((uint)path.Length)];
                }
            }

            namespace Dalamud.Injector
            {
                public static class EntryPoint { }

                public sealed class Injector
                {
                    private readonly Process targetProcess;
                    public nint Address { get; private set; }

                    public Injector(Process targetProcess, bool unused)
                    {
                        this.targetProcess = targetProcess;
                        using var module = this.targetProcess.MainModule!;
                        var file = new PeNet.PeFile(module.FileName);
                        var exports = file.ExportedFunctions;
                        SetupLoadLibrary(module, exports);
                        SetupGetProcAddress(module, exports);
                    }

                    private void SetupLoadLibrary(ProcessModule module, uint[] exports)
                    {
                        Address = module.BaseAddress + (int)GetExportedFunctionOffset(exports, "GetLastError");
                        Address = module.BaseAddress + (int)GetExportedFunctionOffset(exports, "LoadLibraryW");
                    }

                    private void SetupGetProcAddress(ProcessModule module, uint[] exports)
                    {
                        Address = module.BaseAddress + (int)GetExportedFunctionOffset(exports, "GetLastError");
                        var offset = GetExportedFunctionOffset(exports, "GetProcAddress");
                        Address = module.BaseAddress + (int)offset;
                    }

                    private uint GetExportedFunctionOffset(uint[] exports, string name) => exports[0];
                }
            }
            """ }, new Dictionary<string, byte[]>(), pack, "InjectorFixture");
        var rules = RuleCompiler.Compile(RuleCompiler.ReadSources(["InjectorPatches.cs"]),
            new Dictionary<string, byte[]>(), pack);
        using var stream = new MemoryStream(original);
        using var module = ModuleDefinition.ReadModule(stream);
        var editor = new RuleEditor(module) { Helpers = RuleInjector.Inject(module, rules, PatchSet.HelperParents) };

        InjectorPatches.ReplaceExportLookup(editor);

        var injector = editor.Type("Dalamud.Injector.Injector");
        var constructor = editor.Method(injector, ".ctor", 2);
        Assert.DoesNotContain(constructor.Body.Instructions, instruction =>
            instruction.Operand is MethodReference method && method.DeclaringType.FullName == "PeNet.PeFile");
        var offset = editor.Method(injector, "GetExportedFunctionOffset", 2);
        Assert.Equal("System.IntPtr", offset.ReturnType.FullName);
        Assert.Equal("System.Diagnostics.ProcessModule", offset.Parameters[0].ParameterType.FullName);
        Assert.Contains(offset.Body.Instructions, instruction =>
            instruction.OpCode == OpCodes.Call && instruction.Operand is MethodReference method
                && method.Name == "ResolveRemoteExportOffset");
        foreach (var name in new[] { "SetupLoadLibrary", "SetupGetProcAddress" })
        {
            var setup = editor.Method(injector, name, 1);
            Assert.Equal(2, setup.Body.Instructions.Count(instruction => instruction.Operand == offset));
        }
    }
}
