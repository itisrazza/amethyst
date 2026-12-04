[<Xunit.Collection("Console")>]
module Amethyst.Compiler.Tests.ExampleTests

open Xunit
open System
open System.IO
open System.Text.RegularExpressions
open Amethyst.Compiler.Pipeline
open Amethyst.Compiler.CompilerOptions
open Amethyst.Compiler.Diagnostics

// ---------------------------------------------------------------------------
// Every example under examples/ that has an "# Expected output" block compiles,
// runs, and prints exactly that.
// ---------------------------------------------------------------------------

let private examplesDir =
    let rec up (dir: DirectoryInfo | null) =
        match dir with
        | null -> failwith "examples/ not found"
        | dir ->
        if Directory.Exists(Path.Combine(dir.FullName, "examples")) && Directory.Exists(Path.Combine(dir.FullName, "src")) then
            Path.Combine(dir.FullName, "examples")
        else up dir.Parent
    up (DirectoryInfo(AppContext.BaseDirectory))

let private expectedOutput (source: string) : string option =
    let m = Regex.Match(source, @"# Expected output:?\s*\n((?:#.*\n?)*)")
    if not m.Success then None
    else
        let lines =
            m.Groups.[1].Value.TrimEnd('\n').Split('\n')
            |> Array.map (fun l -> if l.StartsWith "# " then l.Substring 2 else l.Substring 1)
            |> Array.skipWhile (fun l -> l = "")
        Some (String.Join("\n", lines).Trim('\n'))

let examples () : seq<objnull[]> =
    Directory.GetFiles(examplesDir, "*.am")
    |> Array.filter (fun f -> (expectedOutput (File.ReadAllText f)).IsSome)
    |> Array.sort
    |> Seq.map (fun f -> [| box (Path.GetFileNameWithoutExtension f) |] : objnull[])

let private run (source: string) (file: string) : string * Diagnostic list =
    let oldOut = Console.Out
    use sw = new StringWriter()
    Console.SetOut(sw)
    try
        match compileToMemory source file (forAssembly (nonNull (Path.GetFileNameWithoutExtension file))) with
        | Some asm, diags ->
            use ms = new MemoryStream()
            asm.Write(ms)
            let loaded = Reflection.Assembly.Load(ms.ToArray())
            let entry = nonNull loaded.EntryPoint
            let args = if entry.GetParameters().Length = 0 then [||] else [| box ([||] : string[]) |]
            entry.Invoke(null, args) |> ignore
            sw.ToString(), diags
        | None, diags -> sw.ToString(), diags
    finally
        Console.SetOut(oldOut)

[<Theory>]
[<MemberData(nameof examples)>]
let ``example prints its expected output`` (name: string) =
    let file = Path.Combine(examplesDir, name + ".am")
    let source = File.ReadAllText file
    let output, diags = run source file
    let errors = diags |> List.filter (fun d -> d.Severity = Error)
    Assert.True(errors.IsEmpty, String.Join("\n", errors |> List.map (fun d -> sprintf "%d:%d %s %s" d.Span.Line d.Span.Column d.Code d.Message)))
    Assert.Equal(expectedOutput(source).Value, output.Replace("\r\n", "\n").Trim('\n'))
