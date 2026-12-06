using System.IO;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp.ProjectDecompiler;
using ICSharpCode.Decompiler.Metadata;

namespace TaleOfTwoWaters.Launcher.Core;

/// <summary>
/// Decompiles the player's own game assemblies into workspace/decomp/&lt;name&gt; with the same layout as
/// `ilspycmd -p -o decomp/&lt;name&gt; &lt;dll&gt;`, which some build tools read (class layouts, enum values, craft
/// trees). The output stays on the player's machine and is only read by the tools.
/// </summary>
public static class Decompiler
{
    public static void Decompile(string dll, string outDir, IProgress<string> log, CancellationToken ct)
    {
        if (Directory.Exists(outDir)) Directory.Delete(outDir, true);
        Directory.CreateDirectory(outDir);
        using var module = new PEFile(dll);
        var resolver = new UniversalAssemblyResolver(dll, false, module.DetectTargetFrameworkId());
        resolver.AddSearchDirectory(Path.GetDirectoryName(dll)!);
        var settings = new DecompilerSettings { ThrowOnAssemblyResolveErrors = false };
        var decompiler = new WholeProjectDecompiler(settings, resolver, null, null, null);
        decompiler.DecompileProject(module, outDir, ct);
        log.Report($"  decompiled {Path.GetFileName(dll)} -> {Path.GetFileName(outDir)} ({Directory.EnumerateFiles(outDir, "*.cs", SearchOption.AllDirectories).Count()} files)");
    }
}
