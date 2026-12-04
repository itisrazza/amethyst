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

// ---------------------------------------------------------------------------
// Phase 5 — Static method calls + classes
// ---------------------------------------------------------------------------

[<Fact>]
let ``static method call with return value is correct`` () =
    let source = "def add(a: Int, b: Int): Int\n  a + b\nend\ndef main(): Void\n  var r: Int = add(3, 4)\n  puts r.to_s\nend"
    let output, diags = runProgram source
    Assert.False(hasErrors diags)
    Assert.Contains("7", output)

[<Fact>]
let ``class instantiation and greet method produce correct output`` () =
    let source = """
class User
  property name: String
  property age: Int
  def initialize(name: String, age: Int): Void
    @name = name
    @age = age
  end
  def greet(): String
    "Hello, I'm #{name}!"
  end
end
def main(): Void
  var u: User = User.new("Alice", 30)
  puts u.greet()
end"""
    let output, diags = runProgram source
    Assert.False(hasErrors diags)
    Assert.Contains("Hello, I'm Alice!", output)

[<Fact>]
let ``adult? returns True for age 30`` () =
    let source = """
class User
  property age: Int
  def initialize(age: Int): Void
    @age = age
  end
  def adult?(): Bool
    age >= 18
  end
end
def main(): Void
  var u: User = User.new(30)
  puts u.adult?().to_s
end"""
    let output, diags = runProgram source
    Assert.False(hasErrors diags)
    Assert.Contains("True", output)

[<Fact>]
let ``adult? returns False for age 15`` () =
    let source = """
class User
  property age: Int
  def initialize(age: Int): Void
    @age = age
  end
  def adult?(): Bool
    age >= 18
  end
end
def main(): Void
  var u: User = User.new(15)
  puts u.adult?().to_s
end"""
    let output, diags = runProgram source
    Assert.False(hasErrors diags)
    Assert.Contains("False", output)

// ---------------------------------------------------------------------------
// Type-directed emission
// ---------------------------------------------------------------------------

let private greeterClass = """
class Greeter
  property name: String
  def initialize(name: String): Void
    @name = name
  end
  def greet: Void
    puts "Hi, #{name}"
  end
end
"""

[<Theory>]
[<InlineData("untyped local holding a class instance", "def main: Void\n  greeter = Greeter.new(\"Razz\")\n  greeter.greet\nend", "Hi, Razz")>]
[<InlineData("call chained on new", "def main: Void\n  Greeter.new(\"Razz\").greet\nend", "Hi, Razz")>]
[<InlineData("non-void call used as a statement", "def answer: Int\n  42\nend\ndef main: Void\n  answer()\n  puts \"ok\"\nend", "ok")>]
[<InlineData("untyped Int local", "def main: Void\n  x = 41\n  x = x + 1\n  puts x\nend", "42")>]
[<InlineData("Int widened to Long on declaration", "def main: Void\n  var x: Long = 7\n  puts x\nend", "7")>]
[<InlineData("Int widened to Float in arithmetic", "def main: Void\n  puts 1 + 2.5\nend", "3.5")>]
[<InlineData("Int widened to Float argument", "def half(x: Float): Float\n  x / 2\nend\ndef main: Void\n  puts half(5)\nend", "2.5")>]
[<InlineData("String concatenation", "def main: Void\n  puts \"a\" + \"b\"\nend", "ab")>]
[<InlineData("unannotated public method returns Void", "def greet\n  puts \"hi\"\nend\ndef main: Void\n  greet\nend", "hi")>]
[<InlineData("class without initialize", "class Box\nend\ndef main: Void\n  b = Box.new\n  puts \"made\"\nend", "made")>]
[<InlineData("postfix unless", "def main: Void\n  puts \"shown\" unless false\nend", "shown")>]
let ``type-directed emission produces correct output`` (_name: string, mainSource: string, expected: string) =
    let output, diags = runProgram (greeterClass + mainSource)
    Assert.Empty(diags |> List.filter (fun d -> d.Severity = Error))
    Assert.Equal(expected, output.Trim())

[<Theory>]
[<InlineData("array literal", "def main: Void\n  x = [1]\nend")>]
[<InlineData("class inheritance", "class A\nend\nclass B < A\nend\ndef main: Void\n  puts \"x\"\nend")>]
[<InlineData("String equality", "def main: Void\n  puts \"a\" == \"b\"\nend")>]
let ``unsupported constructs are reported instead of emitted`` (_name: string, source: string) =
    match compileToMemory source "<test>" opts with
    | Some _, _ -> failwith "expected compilation to fail"
    | None, diags -> Assert.Contains(diags, fun d -> d.Code = "AM4001")
