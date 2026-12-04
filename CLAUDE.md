# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What This Is

Amethyst is a Ruby-inspired, statically typed programming language that compiles to .NET IL. The language spec is complete and the compiler implementation is in progress.

## Spec Location

All language design is in [`site/src/content/docs/reference/`](site/src/content/docs/reference/), which the docs site publishes as the Language Reference. Start with [`overview.md`](site/src/content/docs/reference/overview.md).

Spec files are Starlight pages:

- The title lives in frontmatter (`title:`), not in an `# H1`; `sidebar.order` follows the overview's contents list.
- Link to other pages with relative `.md` paths (`types.md#generics`); a build plugin rewrites them to site routes, and the build fails on broken links or anchors.
- Fence Amethyst code as ` ```amethyst `.
- `:::tip` asides in spec files are jokes and other non-normative asides. Rules belong in the body text, never in an aside.

Jokes go in the guides and other prose pages. The API reference (`site/src/content/docs/api/`) is facts only: no jokes, and every signature and status must match the code. Mark anything not yet implemented (or not yet usable from the compiler) as such.

**Always update the relevant spec file immediately when a design decision is made.** Do not batch updates or defer them to the end of a session.

Sections marked `[TBD]` are open design questions. Sections marked `*(deferred)*` in the overview are intentionally postponed.

## Commands

```bash
dotnet build                         # build the whole solution
dotnet test                          # run all tests (compiler + runtime)
dotnet test --no-build -q            # fast test run after a build

# Run a specific test class or method:
dotnet test --filter "FullyQualifiedName~LexerTests"
dotnet test --filter "FullyQualifiedName~ParserTests.nullable_type"

# Try the check pipeline on a source file:
dotnet run --project src/Amethyst.Compiler.Cli -- check examples/hello.am

# Docs site (Astro Starlight), from site/:
npm run dev                          # local preview at http://localhost:4321/amethyst/
npm run build                        # build into site/dist/ and validate all links
```

## Solution Structure

```
src/
  Amethyst.Compiler/          F# — core compiler library (lexer, parser, type checker, emitter)
  Amethyst.Compiler.Cli/      C# — `am` CLI (currently implements `am check`)
  Amethyst.Runtime/           C# — Symbol, ControlFlowException, compiler attributes
  Amethyst.Core/              C# — Enumerable mixin, String extensions, Kernel
  Amethyst.Test/              C# — RSpec-style test framework
  Amethyst.Sdk/               MSBuild SDK (.targets, .props)
tests/
  Amethyst.Compiler.Tests/    F#/xUnit — all compiler phase tests
  Amethyst.Runtime.Tests/     C#/xUnit
  Amethyst.Test.Tests/        C#/xUnit
examples/                     Sample .am source files
site/                         Docs site (Astro Starlight), deployed to GitHub Pages
  src/content/docs/reference/ Language specification (20 files)
  src/content/docs/api/       API reference for Amethyst.Runtime, .Core and .Test
  src/grammars/               Amethyst TextMate grammar for code highlighting
```

## Compiler Internal Layout

```
src/Amethyst.Compiler/
  Lexer/
    Token.fs        — TokenKind DU + SourceSpan; contract between lexer and parser
    LexerError.fs   — error codes AM1001–AM1007
    Lexer.fs        — source → Token list
  Parser/
    Ast.fs          — all AST node DUs (Expr, Decl, TypeRef, etc.); contract for all passes
    ParseError.fs   — error codes AM2001–AM2010
    Parser.fs       — recursive descent: Token list → Program
  TypeChecker/
    Types.fs        — ResolvedType DU + displayName
    SymbolTable.fs  — immutable scope chain, builtinTypes
    TypeError.fs    — error codes AM3001–AM3012
    TypeChecker.fs  — type checker; records the type of every inferred Expr for the emitter
  Emitter/
    NameMangler.fs  — snake_case↔PascalCase, ?/! mangling, propertyAccessors
    EmitError.fs    — error codes AM4001–AM4004 (unsupported construct, missing type info, …)
    IlEmitter.fs    — Mono.Cecil emitter
  Pipeline.fs       — public API: compileToMemory, compileToFile, check
  Diagnostics.fs    — Diagnostic type, error/warning helpers
  CompilerOptions.fs
```

## Pipeline Flow

```
tokenise (Lexer.fs)  →  parse (Parser.fs)  →  check (TypeChecker.fs)  →  emit (IlEmitter.fs)
     ↓                       ↓                       ↓                         ↓
Token list            Program (Decl list)      CheckResult              AssemblyDefinition
```

`Pipeline.check` runs lex + parse + type check only (no emit). `Pipeline.compileToMemory` runs all four phases.

**The emitter takes its types from the checker.** `CheckResult.ExprTypes` maps each `Expr` node (by reference identity) to its `ResolvedType`, and `CheckResult.Table` is the symbol table with user classes and methods registered. The emitter never infers types itself; if the checker skips a sub-expression, the emitter reports AM4002.

**The emitter never silently falls back.** Anything it cannot translate is reported as AM4001, and the pipeline discards the assembly when the emitter reports errors. `emitExpr` returns whether it pushed a value; statement lists pop unused values, and a non-`Void` method body leaves its last expression's value as the return value.

## Key Architecture Decisions

**Token design:** `ColonColon` is a single token for both `::` namespace separator and `::` keyword-arg marker. The parser resolves which from grammar position. `String?` is lexed as `Ident "String?"` — `parseSimpleType` strips the `?` suffix and wraps in `Nullable`.

**Significant newlines:** The lexer emits `Newline` tokens only after expression-ending tokens (`endsStatement` predicate) and only when `bracketDepth = 0`. Newlines inside `()`, `[]`, `{}` are suppressed.

**String interpolation:** The lexer produces a flat segment list: `Text | InterpolationStart | Text(inner source) | InterpolationEnd`. `buildStringParts` in Parser.fs sub-lexes the inner source to get the interpolation expression.

**Name mangling** (`NameMangler.fs`):
- `valid?` → `IsValid` (`Bool` return unless annotated); `has_error?` → `HasError` (prefix `Has/Is/Can/Should/Will/Must/Needs` preserved)
- `save!` → `Save`; plain `save_user` → `SaveUser`
- `propertyAccessors "name"` → `("Name", "get_Name", "set_Name")`

**Multi-assign parsing:** `a, b = rhs` is handled in `parseAssign` — after parsing the first term, if `,` follows a `LocalRef`/`InstanceVar`, collect targets then expect `=`.

**Postfix if/unless:** applied once per statement in `parseStatement` (`parsePostfix`), never on primaries, so `log message unless quiet?` wraps the whole call. Paren-less call arguments continue only after a comma, so a following `if`/`unless` ends the argument list.

**Bareword identifiers:** The parser produces `LocalRef` for `tick` with no arguments. The type checker is responsible for resolving whether this is a local variable or a method call with no args.

## F# Compiler Caveats

These are live traps to avoid:

- **`Assign` ambiguity:** Both `TokenKind.Assign` (the `=` token) and `Ast.Assign` (the expression DU case) are in scope in Parser.fs. Always qualify: `TokenKind.Assign` for the token, `Ast.Assign` for the AST node.
- **`StringSegment.Text` not `Token.Text`:** In parser scope, `Token` refers to the record type, not the module. Use `StringSegment.Text`, `StringSegment.InterpolationStart`, etc.
- **`let rec displayName`:** `displayName` in Types.fs calls itself recursively — it must be `let rec`.
- **F# interpolated strings:** Avoid `$"..."` with single-quoted string literals inside interpolations (FS3373). Use `"a" + "b"` or a `let sep = ", "` binding instead.

## Key Design Decisions (Settled)

Do not re-open these without explicit user direction.

**Syntax**
- `end` blocks, Ruby-style (`def/end`, `do/end`, `class/end`)
- `name: Type` for positional parameters, `name:: Type` for keyword parameters
- `::` is the namespace separator everywhere (e.g. `MyApp::Models::User`)
- `@[AttributeName]` for attributes (maps to .NET `System.Attribute`)
- `property`/`getter`/`setter` (Crystal-style) for exposing instance variables

**Type system**
- Non-nullable by default; `String?` for nullable; `null_safety off` to opt out per file
- Generics use bracket syntax: `Array[T]`, `Hash[K, V]`
- `if` accepts only `Bool` or `Any?` (nil check) — not arbitrary truthy/falsy
- Only `nil` and `false` are falsy
- `Nil` = the null value; `Void` = no return value; `Never` = bottom type
- Numeric widening: `Byte → Int → Long → Float`; explicit narrowing via `.to_int` etc.

**Methods and closures**
- Both `{ }` and `do/end` block forms are equivalent
- `return` inside a block is non-local (via `ControlFlowReturnException`); `return` inside `->` is local
- `?` methods return `Bool` when the return type is omitted (any visibility); an explicit annotation may choose another type; compile to `IsName`
- `!` methods compile to `Name` (strip `!`) when alone; with a non-`!` twin the pair becomes `TryName`/`Name` (raising), `Name`/`NameInPlace` (in place) or `Name`/`NameBang` (neither) — see overview.md
- Non-`Bool` `?` methods compile to `NameOrDefault` (`T?` return) or `NameQuestion`
- Last expression is implicit return value
- Public/protected/internal methods: omitting return type implies `Nil` (no warning/error); return types are never inferred
- Private methods: return type inferred from last expression; error if type is not concrete (AM3006)
- `super` is a parent object reference — call methods on it explicitly

**Enums and structs**
- Simple enums → `System.Enum`; complex enums (with `initialize`) → enum tag + `Dictionary`-backed data class
- `struct` → value type, no inheritance, maps to .NET struct

**Modules**
- `protocol` / `implements` for interfaces
- `mixin` / `include` for instance-level; `extend` for class-level
- `extension class Foo` for adding methods to existing types

**.NET interop**
- `snake_case` ↔ `PascalCase` mapping is transparent; exact match wins on collision
- `async`/`await` as first-class keywords; return type is written unwrapped (`String` not `Task[String]`)
- `out`/`ref` are explicit keywords at call sites only
- Unsafe pointers are `Pointer[T]`, compiled to C#'s `T*`

## Implementation Status

| Phase | Status |
|---|---|
| Lexer (Token.fs, Lexer.fs) | Complete — full test suite passing |
| Parser (Ast.fs, Parser.fs) | Complete — full test suite passing |
| Type checker | Partial — locals, top-level methods, classes with properties, operators, conditions |
| IL emitter | Partial — top-level methods, classes (properties, constructors, instance methods), if/unless/while/until/loop, numeric widening, string concat; everything else reports AM4001 |
| `am check` CLI | Working |
| `am build` / `am run` | Working |
| Amethyst.Core / Amethyst.Test | Stubs |

## Deferred / Out of Scope

- Pattern matching in `case/when` (uses value/type/range matching for now)
- Concurrency model (threads, fibers, channels)
- Compile-time attribute macros (`attribute-macros.md`)
- Formatter (`am fmt`)
- Language server / LSP
