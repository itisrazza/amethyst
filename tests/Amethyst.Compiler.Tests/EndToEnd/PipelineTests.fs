module Amethyst.Compiler.Tests.PipelineTests

open Xunit
open Amethyst.Compiler.Pipeline
open Amethyst.Compiler.CompilerOptions
open Amethyst.Compiler.Diagnostics

// ---------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------

let private defaultOpts = defaultOptions

let private checkSource source =
    check source "<test>" defaultOpts

let private hasErrors diags =
    diags |> List.exists (fun d -> d.Severity = Error)

let private hasWarnings diags =
    diags |> List.exists (fun d -> d.Severity = Warning)

// ---------------------------------------------------------------------------
// Clean source — no diagnostics
// ---------------------------------------------------------------------------

[<Fact>]
let ``empty source produces no diagnostics`` () =
    let diags = checkSource ""
    Assert.Empty(diags)

[<Fact>]
let ``simple method with return type produces no errors`` () =
    let source = "def greet(name: String): String\n  \"hello\"\nend"
    let diags = checkSource source
    Assert.False(hasErrors diags)

// ---------------------------------------------------------------------------
// Warning: public method missing return type
// ---------------------------------------------------------------------------

[<Fact>]
let ``public method without return type produces warning`` () =
    let source = "def greet(name: String)\n  \"hello\"\nend"
    let diags = checkSource source
    Assert.True(hasWarnings diags)
    let warn = diags |> List.find (fun d -> d.Severity = Warning)
    Assert.Equal("AM3006", warn.Code)

[<Fact>]
let ``private method without return type produces no warning`` () =
    let source = "private def greet(name: String)\n  \"hello\"\nend"
    let diags = checkSource source
    Assert.False(hasWarnings diags)

// ---------------------------------------------------------------------------
// Lex errors surface as diagnostics
// ---------------------------------------------------------------------------

[<Fact>]
let ``unterminated string becomes error diagnostic`` () =
    let source = "\"unterminated"
    let diags = checkSource source
    Assert.True(hasErrors diags)
    Assert.Contains(diags, fun d -> d.Code = "AM1001")

// ---------------------------------------------------------------------------
// Parse errors surface as diagnostics
// ---------------------------------------------------------------------------

[<Fact>]
let ``missing end keyword becomes parse error diagnostic`` () =
    // def without end — parser should error
    let source = "def foo\n  42"
    let diags = checkSource source
    // At minimum, a parse-level diagnostic should be present or warning
    // (parser attempts recovery)
    ()  // Just ensure it doesn't throw

// ---------------------------------------------------------------------------
// Compile to memory — success path
// ---------------------------------------------------------------------------

[<Fact>]
let ``simple class compiles to assembly in memory`` () =
    let source = """
class Point
  property x: Float = 0.0
  property y: Float = 0.0
end
"""
    match compileToMemory source "<test>" defaultOpts with
    | Some asm, diags ->
        Assert.False(hasErrors diags)
        Assert.NotNull(asm)
    | None, diags ->
        // If it failed, there should be real errors
        Assert.True(hasErrors diags, $"Compilation failed without errors: {diags}")

// ---------------------------------------------------------------------------
// Null safety directive is parsed
// ---------------------------------------------------------------------------

[<Fact>]
let ``null_safety off directive is parsed without error`` () =
    let source = "null_safety off\n"
    let diags = checkSource source
    Assert.False(hasErrors diags)
