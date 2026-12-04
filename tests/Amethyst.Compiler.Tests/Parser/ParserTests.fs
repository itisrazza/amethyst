module Amethyst.Compiler.Tests.ParserTests

open Xunit
open Amethyst.Compiler.Parser.Ast
open Amethyst.Compiler.Parser.Parser

// ---------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------

let private parse source =
    let program, _, parseErrors = parseSource source "<test>"
    program, parseErrors

let private parseDecls source =
    let prog, errs = parse source
    Assert.Empty(errs)
    prog.Declarations

let private parseExprStmt source =
    match parseDecls source with
    | [ExprStatement e] -> e
    | [MethodDecl m] ->
        match m.Body with
        | Some [e] -> e
        | _ -> failwith "Expected single expression in method body"
    | other -> failwith $"Expected single ExprStatement, got {other}"

// ---------------------------------------------------------------------------
// Literal expressions
// ---------------------------------------------------------------------------

[<Fact>]
let ``integer literal`` () =
    match parseExprStmt "42" with
    | IntLiteral (42L, _) -> ()
    | other -> Assert.Fail $"Got {other}"

[<Fact>]
let ``float literal`` () =
    match parseExprStmt "3.14" with
    | FloatLiteral (3.14, _) -> ()
    | other -> Assert.Fail $"Got {other}"

[<Fact>]
let ``bool true`` () =
    match parseExprStmt "true" with
    | BoolLiteral (true, _) -> ()
    | other -> Assert.Fail $"Got {other}"

[<Fact>]
let ``bool false`` () =
    match parseExprStmt "false" with
    | BoolLiteral (false, _) -> ()
    | other -> Assert.Fail $"Got {other}"

[<Fact>]
let ``nil literal`` () =
    match parseExprStmt "nil" with
    | NilLiteral _ -> ()
    | other -> Assert.Fail $"Got {other}"

[<Fact>]
let ``symbol literal`` () =
    match parseExprStmt ":hello" with
    | SymbolLiteral ("hello", _) -> ()
    | other -> Assert.Fail $"Got {other}"

[<Fact>]
let ``string literal`` () =
    match parseExprStmt "\"hello\"" with
    | StringLiteral ([TextPart "hello"], _) -> ()
    | other -> Assert.Fail $"Got {other}"

// ---------------------------------------------------------------------------
// Arithmetic operator precedence
// ---------------------------------------------------------------------------

[<Fact>]
let ``addition and multiplication respect precedence`` () =
    // 1 + 2 * 3 should parse as 1 + (2 * 3)
    match parseExprStmt "1 + 2 * 3" with
    | BinaryOp ("+", IntLiteral (1L, _), BinaryOp ("*", IntLiteral (2L, _), IntLiteral (3L, _), _), _) -> ()
    | other -> Assert.Fail $"Wrong precedence: {other}"

[<Fact>]
let ``exponentiation is right-associative`` () =
    // 2 ** 3 ** 4 should parse as 2 ** (3 ** 4)
    match parseExprStmt "2 ** 3 ** 4" with
    | BinaryOp ("**", IntLiteral (2L, _), BinaryOp ("**", IntLiteral (3L, _), IntLiteral (4L, _), _), _) -> ()
    | other -> Assert.Fail $"Wrong associativity: {other}"

[<Fact>]
let ``unary negation`` () =
    match parseExprStmt "-42" with
    | UnaryOp ("-", IntLiteral (42L, _), _) -> ()
    | other -> Assert.Fail $"Got {other}"

// ---------------------------------------------------------------------------
// Method definitions
// ---------------------------------------------------------------------------

[<Fact>]
let ``simple method with positional params`` () =
    let decls = parseDecls "def greet(name: String, age: Int): Void\nend"
    match decls with
    | [MethodDecl m] ->
        Assert.Equal("greet", m.Name)
        Assert.Equal(2, m.Params.Length)
        let nameP = m.Params.[0]
        Assert.Equal("name", nameP.Name)
        Assert.Equal(Positional, nameP.Kind)
        let ageP = m.Params.[1]
        Assert.Equal("age", ageP.Name)
    | other -> Assert.Fail $"Expected MethodDecl, got {other}"

[<Fact>]
let ``keyword parameter uses double-colon syntax`` () =
    let decls = parseDecls "def create(name:: String): Void\nend"
    match decls with
    | [MethodDecl m] ->
        let p = m.Params |> List.exactlyOne
        Assert.Equal("name", p.Name)
        Assert.Equal(Keyword, p.Kind)
    | other -> Assert.Fail $"Expected MethodDecl, got {other}"

[<Fact>]
let ``variadic positional parameter`` () =
    let decls = parseDecls "def log(*args: String): Void\nend"
    match decls with
    | [MethodDecl m] ->
        let p = m.Params |> List.exactlyOne
        Assert.Equal(Variadic, p.Kind)
    | other -> Assert.Fail $"Expected MethodDecl, got {other}"

[<Fact>]
let ``block parameter`` () =
    let decls = parseDecls "def each(&block: (Int) -> Void): Void\nend"
    match decls with
    | [MethodDecl m] ->
        let p = m.Params |> List.exactlyOne
        Assert.Equal(BlockParam, p.Kind)
    | other -> Assert.Fail $"Expected MethodDecl, got {other}"

[<Fact>]
let ``static method uses self dot syntax`` () =
    let decls = parseDecls "def self.create(): User\nend"
    match decls with
    | [MethodDecl m] ->
        Assert.True(m.IsStatic)
        Assert.Equal("create", m.Name)
    | other -> Assert.Fail $"Expected static MethodDecl, got {other}"

[<Fact>]
let ``async method`` () =
    let decls = parseDecls "async def fetch(url: String): String\nend"
    match decls with
    | [MethodDecl m] ->
        Assert.True(m.IsAsync)
    | other -> Assert.Fail $"Expected async MethodDecl, got {other}"

// ---------------------------------------------------------------------------
// Class declarations
// ---------------------------------------------------------------------------

[<Fact>]
let ``simple class`` () =
    let decls = parseDecls "class User\nend"
    match decls with
    | [ClassDecl c] ->
        Assert.Equal("User", c.Name)
        Assert.Empty(c.Members)
    | other -> Assert.Fail $"Got {other}"

[<Fact>]
let ``class with inheritance`` () =
    let decls = parseDecls "class Admin < User\nend"
    match decls with
    | [ClassDecl c] ->
        Assert.Equal("Admin", c.Name)
        Assert.True(c.Parent.IsSome)
    | other -> Assert.Fail $"Got {other}"

[<Fact>]
let ``class with implements`` () =
    let decls = parseDecls "class Dog\nimplements Animal\nend"
    match decls with
    | [ClassDecl c] ->
        Assert.NotEmpty(c.Implements)
    | other -> Assert.Fail $"Got {other}"

[<Fact>]
let ``generic class`` () =
    let decls = parseDecls "class Stack[T]\nend"
    match decls with
    | [ClassDecl c] ->
        Assert.NotEmpty(c.TypeParams)
        let (name, _) = c.TypeParams.[0]
        Assert.Equal("T", name)
    | other -> Assert.Fail $"Got {other}"

// ---------------------------------------------------------------------------
// Control flow
// ---------------------------------------------------------------------------

[<Fact>]
let ``if expression`` () =
    match parseExprStmt "if x\n  y\nend" with
    | If (LocalRef ("x", _), [LocalRef ("y", _)], [], None, _) -> ()
    | other -> Assert.Fail $"Got {other}"

[<Fact>]
let ``if with else`` () =
    match parseExprStmt "if cond\n  a\nelse\n  b\nend" with
    | If (_, _, [], Some [LocalRef ("b", _)], _) -> ()
    | other -> Assert.Fail $"Got {other}"

[<Fact>]
let ``unless expression`` () =
    match parseExprStmt "unless done\n  retry\nend" with
    | Unless (LocalRef ("done", _), [Retry _], None, _) -> ()
    | other -> Assert.Fail $"Got {other}"

[<Fact>]
let ``while loop`` () =
    match parseExprStmt "while running?\n  tick\nend" with
    | While (LocalRef ("running?", _), [LocalRef ("tick", _)], _) -> ()
    | other -> Assert.Fail $"Got {other}"

[<Fact>]
let ``postfix if`` () =
    match parseExprStmt "return if invalid?" with
    | PostfixIf (Return (None, _), LocalRef ("invalid?", _), _) -> ()
    | other -> Assert.Fail $"Got {other}"

[<Fact>]
let ``postfix unless applies to a paren-less command call`` () =
    match parseExprStmt "puts \"shown\" unless hidden" with
    | PostfixUnless (Call (None, "puts", [], [PosArg (StringLiteral _)], None, _), LocalRef ("hidden", _), _) -> ()
    | other -> Assert.Fail $"Got {other}"

[<Fact>]
let ``paren-less call arguments must be comma-separated`` () =
    match parseDecls "puts \"a\" \"b\"" with
    | ExprStatement (Call (None, "puts", [], [PosArg _], None, _)) :: _ -> ()
    | other -> Assert.Fail $"Got {other}"

[<Fact>]
let ``case when`` () =
    let src = "case x\nwhen :active then \"active\"\nelse \"other\"\nend"
    match parseExprStmt src with
    | Case (Some (LocalRef ("x", _)), [w], Some [StringLiteral _], _) ->
        Assert.Single(w.Patterns) |> ignore
    | other -> Assert.Fail $"Got {other}"

// ---------------------------------------------------------------------------
// Blocks and closures
// ---------------------------------------------------------------------------

[<Fact>]
let ``brace block`` () =
    match parseExprStmt "[1, 2].map { |x| x * 2 }" with
    | Call (Some (ArrayLiteral _), "map", [], [], Some block, _) ->
        Assert.False(block.IsDoEnd)
        Assert.Equal(1, block.Params.Length)
    | other -> Assert.Fail $"Got {other}"

[<Fact>]
let ``do end block`` () =
    let src = "[1, 2].map do |x|\n  x * 2\nend"
    match parseExprStmt src with
    | Call (Some (ArrayLiteral _), "map", [], [], Some block, _) ->
        Assert.True(block.IsDoEnd)
    | other -> Assert.Fail $"Got {other}"

[<Fact>]
let ``lambda arrow syntax`` () =
    match parseExprStmt "->(x: Int) { x * 2 }" with
    | Lambda (false, [p], Inferred, [BinaryOp ("*", LocalRef ("x", _), IntLiteral (2L, _), _)], _) ->
        Assert.Equal("x", p.Name)
    | other -> Assert.Fail $"Got {other}"

// ---------------------------------------------------------------------------
// Error handling
// ---------------------------------------------------------------------------

[<Fact>]
let ``begin rescue end`` () =
    let src = "begin\n  risky\nrescue Exception => e\n  handle\nend"
    match parseExprStmt src with
    | BeginRescue ([LocalRef ("risky", _)], [r], None, None, _) ->
        Assert.Equal(Some "e", r.Binding)
    | other -> Assert.Fail $"Got {other}"

// ---------------------------------------------------------------------------
// Type references
// ---------------------------------------------------------------------------

[<Fact>]
let ``nullable type annotation`` () =
    let decls = parseDecls "def foo(x: String?): Void\nend"
    match decls with
    | [MethodDecl m] ->
        let p = m.Params |> List.exactlyOne
        match p.TypeAnnot with
        | Nullable (Named ("String", [])) -> ()
        | other -> Assert.Fail $"Expected Nullable String, got {other}"
    | other -> Assert.Fail $"Got {other}"

[<Fact>]
let ``generic type annotation`` () =
    let decls = parseDecls "def foo(x: Array[String]): Void\nend"
    match decls with
    | [MethodDecl m] ->
        let p = m.Params |> List.exactlyOne
        match p.TypeAnnot with
        | Named ("Array", [Named ("String", [])]) -> ()
        | other -> Assert.Fail $"Expected Array[String], got {other}"
    | other -> Assert.Fail $"Got {other}"

[<Fact>]
let ``function type annotation`` () =
    let decls = parseDecls "def each(&block: (Int) -> Void): Void\nend"
    match decls with
    | [MethodDecl m] ->
        let p = m.Params |> List.exactlyOne
        match p.TypeAnnot with
        | Function ([Named ("Int", [])], Named ("Void", []), None) -> ()
        | other -> Assert.Fail $"Expected (Int) -> Void, got {other}"
    | other -> Assert.Fail $"Got {other}"

// ---------------------------------------------------------------------------
// Enums
// ---------------------------------------------------------------------------

[<Fact>]
let ``simple enum`` () =
    let src = "enum Direction\n  North\n  South\n  East\n  West\nend"
    match parseDecls src with
    | [EnumDecl e] ->
        Assert.Equal("Direction", e.Name)
        Assert.Equal(4, e.Cases.Length)
        Assert.Equal("North", e.Cases.[0].Name)
    | other -> Assert.Fail $"Got {other}"

[<Fact>]
let ``enum with explicit value`` () =
    let src = "enum Priority\n  Low\n  High = 10\nend"
    match parseDecls src with
    | [EnumDecl e] ->
        let high = e.Cases |> List.find (fun c -> c.Name = "High")
        Assert.True(high.Value.IsSome)
    | other -> Assert.Fail $"Got {other}"

// ---------------------------------------------------------------------------
// Properties
// ---------------------------------------------------------------------------

[<Fact>]
let ``property declaration`` () =
    let src = "class Foo\n  property name: String\nend"
    match parseDecls src with
    | [ClassDecl c] ->
        match c.Members with
        | [PropertyDecl p] ->
            Assert.Equal("name", p.Name)
            Assert.Equal(PropertyRW, p.Kind)
        | other -> Assert.Fail $"Expected PropertyDecl, got {other}"
    | other -> Assert.Fail $"Got {other}"

[<Fact>]
let ``getter only declaration`` () =
    let src = "class Foo\n  getter id: Int\nend"
    match parseDecls src with
    | [ClassDecl c] ->
        match c.Members with
        | [PropertyDecl p] -> Assert.Equal(GetterOnly, p.Kind)
        | other -> Assert.Fail $"Got {other}"
    | other -> Assert.Fail $"Got {other}"

// ---------------------------------------------------------------------------
// Destructuring
// ---------------------------------------------------------------------------

[<Fact>]
let ``multiple assignment`` () =
    match parseExprStmt "a, b = [1, 2]" with
    | MultiAssign ([BindTarget ("a", _); BindTarget ("b", _)], ArrayLiteral _, _) -> ()
    | other -> Assert.Fail $"Got {other}"

// ---------------------------------------------------------------------------
// Namespace
// ---------------------------------------------------------------------------

[<Fact>]
let ``file-scoped namespace`` () =
    let decls = parseDecls "namespace MyApp::Models"
    match decls with
    | [NamespaceDecl ns] ->
        Assert.Equal("MyApp::Models", ns.Name)
        Assert.True(ns.Body.IsNone)
    | other -> Assert.Fail $"Got {other}"

[<Fact>]
let ``block-scoped namespace`` () =
    let src = "namespace MyApp do\n  class User\n  end\nend"
    match parseDecls src with
    | [NamespaceDecl ns] ->
        Assert.True(ns.Body.IsSome)
        Assert.NotEmpty(ns.Body.Value)
    | other -> Assert.Fail $"Got {other}"

// ---------------------------------------------------------------------------
// Error recovery: parser should not panic on bad input
// ---------------------------------------------------------------------------

[<Fact>]
let ``parser produces errors on invalid input`` () =
    let _, errors = parse "def (\nend"
    Assert.NotEmpty(errors)
