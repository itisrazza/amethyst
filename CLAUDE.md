# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What This Is

Amethyst is a Ruby-inspired, statically typed programming language that compiles to .NET IL. It targets developers familiar with Ruby who want type safety, .NET interop, and the ability to build full production projects — not just scripts.

The repository is currently transitioning from the **specification phase** to **implementation**. The language spec is complete. The next step is building the compiler.

## Spec Location

All language design is in [`docs/spec/`](docs/spec/). Start with [`overview.md`](docs/spec/overview.md) for goals and the full contents list.

**Always update the relevant spec file immediately when a design decision is made.** Do not batch updates or defer them to the end of a session.

Sections marked `[TBD]` are open design questions. Sections marked `*(deferred)*` in the overview are intentionally postponed.

## Key Design Decisions

These are settled — do not re-open them without the user's explicit direction:

**Syntax**
- `end` blocks, Ruby-style (`def/end`, `do/end`, `class/end`)
- `name: Type` for positional parameters, `name:: Type` for keyword parameters
- `::` is the namespace separator everywhere (e.g. `MyApp::Models::User`)
- `@[AttributeName]` for attributes (maps to .NET `System.Attribute`)
- `property`/`getter`/`setter` (Crystal-style) for exposing instance variables

**Type system**
- Static typing with inference — annotate where it matters
- Non-nullable by default; `String?` for nullable; `null_safety off` to opt out per file
- Generics use bracket syntax: `Array[T]`, `Hash[K, V]`
- `if` accepts only `Bool` or `Any?` (nil check) — not arbitrary types
- Only `nil` and `false` are falsy

**Types**
- `Nil` = the null value; `Void` = no return value; `Never` = never returns (bottom type)
- `self` in type position = the declaring type; `super` in type position = the parent type
- Structural typing via omitted parameter types — private methods only; complexity-bounded
- Numeric coercions follow C# rules: `Byte → Int → Long → Float` widening; explicit narrowing via `.to_int` etc.

**Methods and closures**
- Both `{ }` and `do/end` block forms are equivalent
- Receiver blocks use `with`: `&block: () -> Void with HtmlBuilder`
- `yield receiver` passes the receiver as `self` inside a receiver block
- `return` inside a block is non-local (exits enclosing method) via `ControlFlowReturnException`
- `return` inside a lambda (`->`) is local
- `?` methods must return `Bool`; compile to `IsName` for .NET consumers
- `!` methods compile to `Name` (strip `!`); collision with non-`!` variant is a compile error
- Last expression is implicit return value; public methods warn if return type is unannotated
- `super` is a parent object reference — call methods on it explicitly (`super.method_name`)

**Enums and structs**
- `enum` — simple enums compile to `System.Enum`; complex enums (with `initialize`) compile to enum tag + data class with `Dictionary` lookup
- Enum values accessed via `EnumType.snake_case_value`; `.value` shorthand in `case/when`
- `struct` — value type with public fields and methods; no inheritance; maps to .NET `struct`

**Modules**
- `namespace` / `using` for namespaces
- `protocol` / `implements` for interfaces (with optional default implementations)
- `mixin` / `include` for instance-level mixin inclusion; `extend` for class-level
- `requires` or `abstract` for mixin/abstract class requirements
- `extension class Foo` for adding methods to existing types
- `abstract class` for non-instantiable base classes

**Project system**
- `am` CLI (Go-style: `am build`, `am run`, `am test`, `am add <package>`)
- `project.am` holds all config in Amethyst block syntax
- Thin `.amethystproj` XML stub for `dotnet` / MSBuild SDK integration
- NuGet for package management

**.NET interop**
- `snake_case` ↔ `PascalCase` mapping is transparent; exact match wins on collision
- `@[AmethystName("original")]` added automatically to preserve Amethyst names in IL
- `async`/`await` as first-class keywords; return type is written unwrapped (`String` not `Task[String]`)
- `out`/`ref` are explicit keywords at call sites only (not in Amethyst method signatures)
- Bidirectional: Amethyst calls C#, C# calls Amethyst

## Planned Architecture

When implementation begins, the compiler will consist of:

1. **Lexer** — tokenises `.am` source files
2. **Parser** — produces a typed AST
3. **Type checker** — resolves types, infers where omitted, checks constraints
4. **IL emitter** — emits .NET IL via `System.Reflection.Emit` or similar
5. **MSBuild SDK** (`Amethyst.Sdk`) — integrates with `dotnet build`
6. **`am` CLI** — wraps the compiler and `dotnet` with a Go-style interface

Standard library split:
- `Amethyst.Runtime` — language plumbing (`Symbol`, `ControlFlowException`, compiler attributes)
- `Amethyst.Core` — class library extensions, `Enumerable` mixin, kernel methods
- `Amethyst.Test` — RSpec-style testing framework (separate NuGet package)

## Deferred / Future Work

The following are intentionally out of scope for the initial implementation:

- Pattern matching (deferred — `case/when` uses value/type/range matching for now)
- Concurrency model (threads, fibers, channels)
- Compile-time attribute macros (`attribute-macros.md`)
