using System;
using System.IO;

var cmd = args.Length > 0 ? args[0] : "--help";

switch (cmd)
{
    case "check":
        return RunCheck(args[1..]);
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

static void PrintUsage()
{
    Console.WriteLine("am — Amethyst compiler");
    Console.WriteLine();
    Console.WriteLine("Commands:");
    Console.WriteLine("  am check <file.am>   Lex, parse and type-check without emitting");
    Console.WriteLine();
    Console.WriteLine("Stage: check pipeline complete (emit is a stub)");
}
