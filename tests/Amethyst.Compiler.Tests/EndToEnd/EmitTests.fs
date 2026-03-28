module Amethyst.Compiler.Tests.EmitTests

open Xunit
open System
open System.IO
open Amethyst.Compiler.Pipeline
open Amethyst.Compiler.CompilerOptions
open Amethyst.Compiler.Diagnostics

// ---------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------

let private opts = defaultOptions

/// Compile a source string and, if successful, execute the entry point via
/// reflection while capturing stdout. Returns (captured output, diagnostics).
let private runProgram (source: string) : string * Diagnostic list =
    let oldOut = Console.Out
    use sw = new StringWriter()
    Console.SetOut(sw)
    try
        match compileToMemory source "<test>" opts with
        | Some cecilAsm, diags ->
            // Serialise the Cecil assembly to bytes and load via reflection.
            use ms = new MemoryStream()
            cecilAsm.Write(ms)
            ms.Position <- 0L
            let loaded = Reflection.Assembly.Load(ms.ToArray())
            let entry  = loaded.EntryPoint
            if entry <> null then
                // Entry point may take string[] or no params — handle both.
                let paramCount = entry.GetParameters().Length
                let args = if paramCount = 0 then [||] else [| box ([||] : string[]) |]
                entry.Invoke(null, args) |> ignore
            sw.ToString(), diags
        | None, diags ->
            sw.ToString(), diags
    finally
        Console.SetOut(oldOut)

let private hasErrors (diags: Diagnostic list) =
    diags |> List.exists (fun d -> d.Severity = Error)

// ---------------------------------------------------------------------------
// Basic output tests
// ---------------------------------------------------------------------------

[<Fact>]
let ``hello world produces correct output`` () =
    let output, diags = runProgram "def main(): Void\n  puts \"Hello, world!\"\nend"
    Assert.False(hasErrors diags)
    Assert.Contains("Hello, world!", output)

[<Fact>]
let ``puts with integer literal via to_s`` () =
    let output, diags = runProgram "def main(): Void\n  var x: Int = 42\n  puts x.to_s\nend"
    Assert.False(hasErrors diags)
    Assert.Contains("42", output)

// ---------------------------------------------------------------------------
// Arithmetic
// ---------------------------------------------------------------------------

[<Fact>]
let ``integer addition result is correct`` () =
    let output, diags = runProgram "def main(): Void\n  var x: Int = 5 + 3\n  puts x.to_s\nend"
    Assert.False(hasErrors diags)
    Assert.Contains("8", output)

[<Fact>]
let ``integer subtraction result is correct`` () =
    let output, diags = runProgram "def main(): Void\n  var x: Int = 10 - 4\n  puts x.to_s\nend"
    Assert.False(hasErrors diags)
    Assert.Contains("6", output)

[<Fact>]
let ``integer multiplication result is correct`` () =
    let output, diags = runProgram "def main(): Void\n  var x: Int = 3 * 7\n  puts x.to_s\nend"
    Assert.False(hasErrors diags)
    Assert.Contains("21", output)

// ---------------------------------------------------------------------------
// If/else branching
// ---------------------------------------------------------------------------

[<Fact>]
let ``if branch taken when condition is true`` () =
    let output, diags = runProgram "def main(): Void\n  if true\n    puts \"yes\"\n  else\n    puts \"no\"\n  end\nend"
    Assert.False(hasErrors diags)
    Assert.Contains("yes", output)
    Assert.DoesNotContain("no", output)

[<Fact>]
let ``else branch taken when condition is false`` () =
    let output, diags = runProgram "def main(): Void\n  if false\n    puts \"yes\"\n  else\n    puts \"no\"\n  end\nend"
    Assert.False(hasErrors diags)
    Assert.Contains("no", output)
    Assert.DoesNotContain("yes", output)

[<Fact>]
let ``if body skipped when condition is false`` () =
    let output, diags = runProgram "def main(): Void\n  if false\n    puts \"should not print\"\n  end\nend"
    Assert.False(hasErrors diags)
    Assert.DoesNotContain("should not print", output)

// ---------------------------------------------------------------------------
// Goal program: arithmetic + comparison + if/else
// ---------------------------------------------------------------------------

[<Fact>]
let ``goal program produces big when x is 8`` () =
    let source = """
def main(): Void
  var x: Int = 5 + 3
  puts x.to_s
  if x > 7
    puts "big"
  else
    puts "small"
  end
end"""
    let output, diags = runProgram source
    Assert.False(hasErrors diags)
    Assert.Contains("8", output)
    Assert.Contains("big", output)
    Assert.DoesNotContain("small", output)
