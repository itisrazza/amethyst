using System;
using System.IO;
using System.Diagnostics;

var cmd = args.Length > 0 ? args[0] : "--help";

switch (cmd)
{
    case "check":
        return RunCheck(args[1..]);
    case "build":
        return RunBuild(args[1..]);
    case "run":
        return RunRun(args[1..]);
    case "parse":
        return RunParse(args[1..]);
    case "--help":
    case "-h":
    default:
        PrintUsage();
        return 0;
}

static int RunCheck(string[] args)
{
    if (args.Length == 0)
    {
        Console.Error.WriteLine("Usage: am check <file.am> [file.am ...]");
        return 1;
    }

    var opts = Amethyst.Compiler.CompilerOptions.defaultOptions;
    var anyErrors = false;

    foreach (var path in args)
    {
        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"am: file not found: {path}");
            anyErrors = true;
            continue;
        }

        var source = File.ReadAllText(path);
        var diags = Amethyst.Compiler.Pipeline.check(source, path, opts);

        foreach (var d in diags)
        {
            var sev = d.Severity.IsError ? "error" : "warning";
            var loc = $"{d.Span.File}:{d.Span.Line}:{d.Span.Column}";
            Console.WriteLine($"{loc}: {sev} [{d.Code}] {d.Message}");
            if (d.Severity.IsError) anyErrors = true;
        }

        if (!diags.IsEmpty)
            Console.WriteLine();
    }

    if (!anyErrors)
        Console.WriteLine("No errors.");

    return anyErrors ? 1 : 0;
}

static int RunBuild(string[] args)
{
    if (args.Length == 0)
    {
        Console.Error.WriteLine("Usage: am build <file.am> [-o output.dll]");
        return 1;
    }

    // Parse flags
    string inputPath = null!;
    string? outputPath = null;
    for (int i = 0; i < args.Length; i++)
    {
        if (args[i] == "-o" && i + 1 < args.Length)
        {
            outputPath = args[++i];
        }
        else
        {
            inputPath = args[i];
        }
    }

    if (!File.Exists(inputPath))
    {
        Console.Error.WriteLine($"am: file not found: {inputPath}");
        return 1;
    }

    // Default output: stem + .dll
    outputPath ??= Path.ChangeExtension(inputPath, ".dll");

    var asmName = Path.GetFileNameWithoutExtension(inputPath);
    var opts = Amethyst.Compiler.CompilerOptions.forAssembly(asmName);

    var source = File.ReadAllText(inputPath);
    var result = Amethyst.Compiler.Pipeline.compileToFile(source, inputPath, outputPath, opts);

    var anyErrors = false;
    foreach (var d in result.Diagnostics)
    {
        var sev = d.Severity.IsError ? "error" : "warning";
        var loc = $"{d.Span.File}:{d.Span.Line}:{d.Span.Column}";
        Console.WriteLine($"{loc}: {sev} [{d.Code}] {d.Message}");
        if (d.Severity.IsError) anyErrors = true;
    }

    if (!result.Success)
        return 1;

    CopyRuntimeLibraries(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);

    // Write .runtimeconfig.json so `dotnet` can execute the output
    var runtimeConfigPath = Path.ChangeExtension(outputPath, ".runtimeconfig.json");
    File.WriteAllText(runtimeConfigPath, """
{
  "runtimeOptions": {
    "tfm": "net10.0",
    "framework": {
      "name": "Microsoft.NETCore.App",
      "version": "10.0.0"
    }
  }
}
""");

    if (!anyErrors)
        Console.WriteLine($"Built: {outputPath}");

    return anyErrors ? 1 : 0;
}

static int RunRun(string[] args)
{
    if (args.Length == 0)
    {
        Console.Error.WriteLine("Usage: am run <file.am>");
        return 1;
    }

    var inputPath = args[0];
    if (!File.Exists(inputPath))
    {
        Console.Error.WriteLine($"am: file not found: {inputPath}");
        return 1;
    }

    var asmName = Path.GetFileNameWithoutExtension(inputPath);
    var tempDir  = Path.Combine(Path.GetTempPath(), "amethyst-" + Guid.NewGuid().ToString("N"));
    var tempDll  = Path.Combine(tempDir, asmName + ".dll");

    Directory.CreateDirectory(tempDir);
    try
    {
        var opts = Amethyst.Compiler.CompilerOptions.forAssembly(asmName);

        var source = File.ReadAllText(inputPath);
        var result = Amethyst.Compiler.Pipeline.compileToFile(source, inputPath, tempDll, opts);

        foreach (var d in result.Diagnostics)
        {
            var sev = d.Severity.IsError ? "error" : "warning";
            var loc = $"{d.Span.File}:{d.Span.Line}:{d.Span.Column}";
            Console.Error.WriteLine($"{loc}: {sev} [{d.Code}] {d.Message}");
        }

        if (!result.Success)
            return 1;

        if (!HasEntryPoint(tempDll))
        {
            Console.Error.WriteLine($"am: {inputPath} has nothing to run: add a `main` method or top-level statements");
            return 1;
        }

        CopyRuntimeLibraries(tempDir);

        // Write runtimeconfig.json
        var runtimeConfigPath = Path.ChangeExtension(tempDll, ".runtimeconfig.json");
        File.WriteAllText(runtimeConfigPath, """
{
  "runtimeOptions": {
    "tfm": "net10.0",
    "framework": {
      "name": "Microsoft.NETCore.App",
      "version": "10.0.0"
    }
  }
}
""");

        // Run the compiled assembly
        var psi = new ProcessStartInfo("dotnet", $"\"{tempDll}\"")
        {
            UseShellExecute = false,
        };
        using var proc = Process.Start(psi);
        if (proc == null) return 1;
        proc.WaitForExit();
        return proc.ExitCode;
    }
    finally
    {
        try { Directory.Delete(tempDir, recursive: true); } catch { }
    }
}

static int RunParse(string[] args)
{
    // Developer aid: prints lexer/parser diagnostics, and the AST with --ast.
    var showAst = args.Contains("--ast");
    var anyErrors = false;
    foreach (var path in args.Where(a => a != "--ast"))
    {
        var (program, diags) = Amethyst.Compiler.Pipeline.parse(File.ReadAllText(path), path).ToValueTuple();
        foreach (var d in diags)
        {
            Console.WriteLine($"{d.Span.File}:{d.Span.Line}:{d.Span.Column}: error [{d.Code}] {d.Message}");
            anyErrors = true;
        }
        if (showAst) Console.WriteLine(program);
    }
    return anyErrors ? 1 : 0;
}

static void PrintUsage()
{
    Console.WriteLine("am — Amethyst compiler");
    Console.WriteLine();
    Console.WriteLine("Commands:");
    Console.WriteLine("  am check <file.am>              Lex, parse and type-check without emitting");
    Console.WriteLine("  am build <file.am> [-o out.dll] Compile to a .NET executable");
    Console.WriteLine("  am run   <file.am>              Compile and immediately run");
}

/// Copies the Amethyst runtime libraries a compiled program references next to it.
static void CopyRuntimeLibraries(string dir)
{
    foreach (var asm in new[] { typeof(Amethyst.Runtime.Symbol).Assembly, typeof(Amethyst.Kernel).Assembly })
    {
        var target = Path.Combine(dir, Path.GetFileName(asm.Location));
        if (!string.Equals(Path.GetFullPath(asm.Location), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
            File.Copy(asm.Location, target, overwrite: true);
    }
}

static bool HasEntryPoint(string dllPath)
{
    using var stream = File.OpenRead(dllPath);
    using var pe = new System.Reflection.PortableExecutable.PEReader(stream);
    return pe.PEHeaders.CorHeader?.EntryPointTokenOrRelativeVirtualAddress is int t && t != 0;
}
