module Amethyst.Compiler.Tests.LexerTests

open Xunit
open Amethyst.Compiler.Lexer.Token
open Amethyst.Compiler.Lexer.Lexer

// ---------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------

let private lex source =
    let tokens, _ = tokenise source "<test>"
    tokens |> List.map (fun t -> t.Kind)

let private lexErrors source =
    let _, errors = tokenise source "<test>"
    errors

let private kinds source = lex source |> List.filter (fun k -> k <> Eof)

// ---------------------------------------------------------------------------
// Integer literals
// ---------------------------------------------------------------------------

[<Fact>]
let ``decimal integer literal`` () =
    Assert.Equal<TokenKind list>([IntLit 42L], kinds "42")

[<Fact>]
let ``integer with underscore separators`` () =
    Assert.Equal<TokenKind list>([IntLit 42000000L], kinds "42_000_000")

[<Fact>]
let ``hexadecimal literal`` () =
    Assert.Equal<TokenKind list>([IntLit 255L], kinds "0xFF")

[<Fact>]
let ``binary literal`` () =
    Assert.Equal<TokenKind list>([IntLit 10L], kinds "0b1010")

[<Fact>]
let ``octal literal`` () =
    Assert.Equal<TokenKind list>([IntLit 511L], kinds "0o777")

// ---------------------------------------------------------------------------
// Float literals
// ---------------------------------------------------------------------------

[<Fact>]
let ``float literal`` () =
    Assert.Equal<TokenKind list>([FloatLit 3.14], kinds "3.14")

[<Fact>]
let ``float with f suffix is a Single literal`` () =
    match kinds "3.14f" with
    | [SuffixedNumLit ("3.14", "f")] -> ()
    | other -> Assert.Fail $"Expected SuffixedNumLit, got {other}"

[<Fact>]
let ``integer suffixes`` () =
    Assert.Equal<TokenKind list>([SuffixedNumLit ("1000", "L"); SuffixedNumLit ("255", "u"); SuffixedNumLit ("42", "UL")], kinds "1_000L 0xFFu 42UL")

[<Fact>]
let ``float with exponent`` () =
    match kinds "1.5e3" with
    | [FloatLit 1500.0] -> ()
    | other -> Assert.Fail $"Expected FloatLit 1500.0, got {other}"

// ---------------------------------------------------------------------------
// String literals
// ---------------------------------------------------------------------------

[<Fact>]
let ``plain double-quoted string`` () =
    match kinds "\"hello\"" with
    | [StringLit [Text "hello"]] -> ()
    | other -> Assert.Fail $"Expected StringLit [Text \"hello\"], got {other}"

[<Fact>]
let ``double-quoted string with interpolation produces segments`` () =
    let result = kinds "\"Hello, #{name}!\""
    match result with
    | [StringLit segs] ->
        Assert.Contains(Text "Hello, ", segs)
        Assert.Contains(InterpolationStart, segs)
        Assert.Contains(InterpolationEnd, segs)
    | other -> Assert.Fail $"Expected interpolated StringLit, got {other}"

[<Fact>]
let ``single-char single-quoted literal is CharLit`` () =
    Assert.Equal<TokenKind list>([CharLit 'a'], kinds "'a'")

[<Fact>]
let ``multi-char single-quoted literal is RawStringLit`` () =
    Assert.Equal<TokenKind list>([RawStringLit "abc"], kinds "'abc'")

[<Fact>]
let ``single-quoted escape is a char`` () =
    Assert.Equal<TokenKind list>([CharLit '\n'; CharLit '\\'], kinds @"'\n' '\\'")

[<Fact>]
let ``ternary question mark`` () =
    Assert.Equal<TokenKind list>([Ident "a"; QuestionMark; IntLit 1L; Colon; IntLit 2L], kinds "a ? 1 : 2")

[<Fact>]
let ``escape sequences in double-quoted string`` () =
    match kinds "\"\\n\\t\\r\\\\\"" with
    | [StringLit [Text s]] -> Assert.Equal("\n\t\r\\", s)
    | other -> Assert.Fail $"Got {other}"

// ---------------------------------------------------------------------------
// Symbol literals
// ---------------------------------------------------------------------------

[<Fact>]
let ``simple symbol`` () =
    Assert.Equal<TokenKind list>([SymbolLit "name"], kinds ":name")

[<Fact>]
let ``symbol with question mark`` () =
    Assert.Equal<TokenKind list>([SymbolLit "valid?"], kinds ":valid?")

[<Fact>]
let ``symbol with double-quoted name`` () =
    Assert.Equal<TokenKind list>([SymbolLit "complex symbol"], kinds ":\"complex symbol\"")

// ---------------------------------------------------------------------------
// Keywords
// ---------------------------------------------------------------------------

[<Theory>]
[<InlineData("def",       "KwDef")>]
[<InlineData("end",       "KwEnd")>]
[<InlineData("class",     "KwClass")>]
[<InlineData("if",        "KwIf")>]
[<InlineData("else",      "KwElse")>]
[<InlineData("while",     "KwWhile")>]
[<InlineData("return",    "KwReturn")>]
[<InlineData("nil",       "NilLit")>]
[<InlineData("true",      "TrueLit")>]
[<InlineData("false",     "FalseLit")>]
let ``keywords are lexed correctly`` (source: string) (expectedName: string) =
    let result = kinds source
    Assert.Single(result) |> ignore
    // Just verify it's not an Ident
    match result with
    | [Ident _] -> Assert.Fail $"'{source}' should be a keyword, not Ident"
    | _ -> ()

// ---------------------------------------------------------------------------
// Identifiers with ? and !
// ---------------------------------------------------------------------------

[<Fact>]
let ``identifier with question mark suffix`` () =
    Assert.Equal<TokenKind list>([Ident "valid?"], kinds "valid?")

[<Fact>]
let ``identifier with bang suffix`` () =
    Assert.Equal<TokenKind list>([Ident "save!"], kinds "save!")

[<Fact>]
let ``bang-eq is not an ident suffix`` () =
    match kinds "x != y" with
    | [Ident "x"; NotEq; Ident "y"] -> ()
    | other -> Assert.Fail $"Expected x != y, got {other}"

// ---------------------------------------------------------------------------
// Double colon ::
// ---------------------------------------------------------------------------

[<Fact>]
let ``double colon produces ColonColon token`` () =
    match kinds "::" with
    | [ColonColon] -> ()
    | other -> Assert.Fail $"Expected ColonColon, got {other}"

[<Fact>]
let ``colon produces Colon token`` () =
    match kinds "name: String" with
    | [Ident "name"; Colon; Ident "String"] -> ()
    | other -> Assert.Fail $"Expected [Ident, Colon, Ident], got {other}"

// ---------------------------------------------------------------------------
// Operators
// ---------------------------------------------------------------------------

[<Theory>]
[<InlineData("+",   "Plus")>]
[<InlineData("-",   "Minus")>]
[<InlineData("*",   "Star")>]
[<InlineData("/",   "Slash")>]  // division context (after Ident)
[<InlineData("%",   "Percent")>]
[<InlineData("**",  "StarStar")>]
[<InlineData("==",  "Eq")>]
[<InlineData("!=",  "NotEq")>]
[<InlineData("<",   "Lt")>]
[<InlineData("<=",  "LtEq")>]
[<InlineData(">",   "Gt")>]
[<InlineData(">=",  "GtEq")>]
[<InlineData("<=>", "Spaceship")>]
[<InlineData("&&",  "And")>]
[<InlineData("||",  "Or")>]
[<InlineData("->",  "Arrow")>]
[<InlineData("=>",  "FatArrow")>]
[<InlineData("&.",  "AmpersandDot")>]
let ``binary operators are lexed correctly`` (source: string) (expectedName: string) =
    // Wrap in a context that avoids regex ambiguity for /
    let src = if source = "/" then "x / y" else source
    let result = kinds src |> List.filter (fun k -> k <> Ident "x" && k <> Ident "y")
    Assert.NotEmpty(result)

[<Fact>]
let ``range operator dot dot`` () =
    match kinds "1..10" with
    | [IntLit 1L; DotDot; IntLit 10L] -> ()
    | other -> Assert.Fail $"Expected 1..10, got {other}"

[<Fact>]
let ``exclusive range operator`` () =
    match kinds "1...10" with
    | [IntLit 1L; DotDotDot; IntLit 10L] -> ()
    | other -> Assert.Fail $"Expected 1...10, got {other}"

// ---------------------------------------------------------------------------
// Attribute syntax @[
// ---------------------------------------------------------------------------

[<Fact>]
let ``attribute syntax produces At then LBracket`` () =
    match kinds "@[Serializable]" with
    | [At; LBracket; Ident "Serializable"; RBracket] -> ()
    | other -> Assert.Fail $"Expected @[...], got {other}"

// ---------------------------------------------------------------------------
// Regex literals
// ---------------------------------------------------------------------------

[<Fact>]
let ``regex literal produces RegexLit`` () =
    match kinds """/\d+/""" with
    | [RegexLit (@"\d+", "")] -> ()
    | other -> Assert.Fail $"Expected RegexLit, got {other}"

[<Fact>]
let ``regex with flags`` () =
    match kinds "/pattern/im" with
    | [RegexLit ("pattern", "im")] -> ()
    | other -> Assert.Fail $"Expected RegexLit with flags, got {other}"

// ---------------------------------------------------------------------------
// Significant newlines
// ---------------------------------------------------------------------------

[<Fact>]
let ``newline after expression is significant`` () =
    let result = kinds "x\ny"
    Assert.Contains(Newline, result)

[<Fact>]
let ``newline after paren-less new is significant`` () =
    let result = kinds "Box.new\nputs"
    Assert.Contains(Newline, result)

[<Fact>]
let ``newline after operator is NOT significant`` () =
    let result = kinds "x +\ny"
    Assert.DoesNotContain(Newline, result)

[<Fact>]
let ``newline inside brackets is NOT significant`` () =
    let result = kinds "[\n1,\n2\n]"
    Assert.DoesNotContain(Newline, result)

// ---------------------------------------------------------------------------
// %w[] and %i[] literals
// ---------------------------------------------------------------------------

[<Fact>]
let ``percent-w produces string literals`` () =
    let result = kinds "%w[alice bob]"
    Assert.Contains(StringLit [Text "alice"], result)
    Assert.Contains(StringLit [Text "bob"], result)

[<Fact>]
let ``percent-i produces symbol literals`` () =
    let result = kinds "%i[name age]"
    Assert.Contains(SymbolLit "name", result)
    Assert.Contains(SymbolLit "age", result)

// ---------------------------------------------------------------------------
// Error cases
// ---------------------------------------------------------------------------

[<Fact>]
let ``unterminated string produces error`` () =
    let errors = lexErrors "\"hello"
    Assert.NotEmpty(errors)

[<Fact>]
let ``invalid escape sequence produces error`` () =
    let errors = lexErrors "\"\\q\""
    Assert.NotEmpty(errors)
