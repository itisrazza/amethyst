module Amethyst.Compiler.Tests.TypeCheckerTests

open Xunit
open Amethyst.Compiler.Pipeline
open Amethyst.Compiler.CompilerOptions
open Amethyst.Compiler.Diagnostics

// ---------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------

let private opts = defaultOptions

let private checkSource src = check src "<test>" opts

let private hasCode code (diags: Diagnostic list) =
    diags |> List.exists (fun d -> d.Code = code)

let private hasErrors (diags: Diagnostic list) =
    diags |> List.exists (fun d -> d.Severity = Error)

let private noErrors (diags: Diagnostic list) =
    not (hasErrors diags)

// ---------------------------------------------------------------------------
// AM3001 — Undefined variable
// ---------------------------------------------------------------------------

[<Fact>]
let ``undefined variable reference emits AM3001`` () =
    // puts x.to_s where x is never declared
    let diags = checkSource "def main(): Void\n  puts undeclared_var.to_s\nend"
    Assert.True(hasCode "AM3001" diags)

[<Fact>]
let ``declared variable does not emit AM3001`` () =
    let diags = checkSource "def main(): Void\n  var x: Int = 5\n  puts x.to_s\nend"
    Assert.False(hasCode "AM3001" diags)

// ---------------------------------------------------------------------------
// AM3002 — Type mismatch in VarDecl
// ---------------------------------------------------------------------------

[<Fact>]
let ``assigning String to Int variable emits AM3002`` () =
    let diags = checkSource "def main(): Void\n  var x: Int = \"hello\"\nend"
    Assert.True(hasCode "AM3002" diags)

[<Fact>]
let ``assigning Int to String variable emits AM3002`` () =
    let diags = checkSource "def main(): Void\n  var x: String = 5\nend"
    Assert.True(hasCode "AM3002" diags)

[<Fact>]
let ``assigning matching type produces no AM3002`` () =
    let diags = checkSource "def main(): Void\n  var x: Int = 5\nend"
    Assert.False(hasCode "AM3002" diags)
    Assert.True(noErrors diags)

[<Fact>]
let ``assigning Int to Long is valid widening`` () =
    let diags = checkSource "def main(): Void\n  var x: Long = 5\nend"
    Assert.False(hasCode "AM3002" diags)

[<Fact>]
let ``assigning Int to Float is valid widening`` () =
    let diags = checkSource "def main(): Void\n  var x: Float = 5\nend"
    Assert.False(hasCode "AM3002" diags)

[<Fact>]
let ``assigning nil to nullable string is valid`` () =
    let diags = checkSource "def main(): Void\n  var x: String? = nil\nend"
    Assert.False(hasCode "AM3002" diags)

// ---------------------------------------------------------------------------
// AM3003 — Non-Bool condition in if
// ---------------------------------------------------------------------------

[<Fact>]
let ``integer condition in if emits AM3003`` () =
    let diags = checkSource "def main(): Void\n  if 5\n    puts \"hi\"\n  end\nend"
    Assert.True(hasCode "AM3003" diags)

[<Fact>]
let ``string condition in if emits AM3003`` () =
    let diags = checkSource "def main(): Void\n  if \"hello\"\n    puts \"hi\"\n  end\nend"
    Assert.True(hasCode "AM3003" diags)

[<Fact>]
let ``bool literal condition produces no AM3003`` () =
    let diags = checkSource "def main(): Void\n  if true\n    puts \"hi\"\n  end\nend"
    Assert.False(hasCode "AM3003" diags)
    Assert.True(noErrors diags)

[<Fact>]
let ``comparison expression as condition produces no AM3003`` () =
    let diags = checkSource "def main(): Void\n  var x: Int = 5\n  if x > 3\n    puts \"big\"\n  end\nend"
    Assert.False(hasCode "AM3003" diags)

[<Fact>]
let ``unless with non-bool condition emits AM3003`` () =
    let diags = checkSource "def main(): Void\n  unless 5\n    puts \"hi\"\n  end\nend"
    Assert.True(hasCode "AM3003" diags)

// ---------------------------------------------------------------------------
// AM3006 — Public method without return type (pre-existing)
// ---------------------------------------------------------------------------

[<Fact>]
let ``public method without return type returns Nil without a warning`` () =
    let diags = checkSource "def greet(name: String)\n  \"hello\"\nend"
    Assert.False(hasCode "AM3006" diags)
    Assert.True(noErrors diags)

[<Fact>]
let ``public method with return type does not emit AM3006`` () =
    let diags = checkSource "def greet(name: String): String\n  \"hello\"\nend"
    Assert.False(hasCode "AM3006" diags)

// ---------------------------------------------------------------------------
// Arithmetic type inference (no errors for valid programs)
// ---------------------------------------------------------------------------

[<Fact>]
let ``integer arithmetic with var produces no errors`` () =
    let diags = checkSource "def main(): Void\n  var x: Int = 5 + 3\nend"
    Assert.True(noErrors diags)

[<Fact>]
let ``arithmetic with to_s call produces no errors`` () =
    let diags = checkSource "def main(): Void\n  var x: Int = 5 + 3\n  puts x.to_s\nend"
    Assert.True(noErrors diags)

[<Fact>]
let ``full goal program produces no errors`` () =
    let source = "def main(): Void\n  var x: Int = 5 + 3\n  puts x.to_s\n  if x > 7\n    puts \"big\"\n  else\n    puts \"small\"\n  end\nend"
    let diags = checkSource source
    Assert.True(noErrors diags)

// ---------------------------------------------------------------------------
// Phase 5 — Method resolution + classes
// ---------------------------------------------------------------------------

[<Fact>]
let ``calling unknown top-level method emits AM3005`` () =
    let diags = checkSource "def main(): Void\n  unknown_method()\nend"
    Assert.True(hasCode "AM3005" diags)

[<Fact>]
let ``calling defined top-level method produces no AM3005`` () =
    let diags = checkSource "def add(a: Int, b: Int): Int\n  a + b\nend\ndef main(): Void\n  var r: Int = add(3, 4)\nend"
    Assert.False(hasCode "AM3005" diags)
    Assert.True(noErrors diags)

[<Fact>]
let ``question method may annotate a non-Bool return type`` () =
    let diags = checkSource "class Cat\n  def alive?(): String\n    \"yes\"\n  end\nend"
    Assert.False(hasCode "AM3007" diags)

[<Fact>]
let ``question method returning Bool produces no AM3007`` () =
    let diags = checkSource "class Cat\n  property alive: Bool\n  def alive?(): Bool\n    alive\n  end\nend"
    Assert.False(hasCode "AM3007" diags)

[<Fact>]
let ``User.new assigned to User variable has no type error`` () =
    let source = "class User\n  property name: String\n  def initialize(name: String): Void\n    @name = name\n  end\nend\ndef main(): Void\n  var u: User = User.new(\"Alice\")\nend"
    let diags = checkSource source
    Assert.True(noErrors diags)
