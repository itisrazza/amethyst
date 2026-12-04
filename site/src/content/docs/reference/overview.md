---
title: "Amethyst Language Specification"
sidebar:
  order: 0
  label: "Overview"
---

Amethyst is a Ruby-inspired, statically typed language that compiles to .NET IL.
Someone familiar with Ruby should be able to pick it up with minimal friction.

## Goals

- Ruby-inspired syntax (`def`/`end`, `do`/`end` blocks, string interpolation, symbols)
- Static typing with inference — annotate where it matters, not everywhere
- Non-nullable by default, with opt-out per file or project for C# interop
- Compile to .NET IL with full bidirectional C# interop
- Useful, actionable compiler error messages
- Limited duck typing via structural typing
- Metaprogramming support, bounded to what works with a static type system
- DSL-building capability (Kotlin-style typed receivers in blocks)
- Code should be fun and expressive to write

## Non-Goals

- A Ruby runtime or full Ruby compatibility
- Unrestricted dynamic dispatch at runtime
- Scripting-only use — Amethyst is intended for full projects

:::tip[If you wanted Ruby]
Ruby is right there, and it's lovely. Say hi from us.
:::

:::tip[If you like this]
You should really use [Crystal](https://crystal-lang.org/) instead (if you don't want
.NET).
:::

## Language Ethos

Amethyst borrows Ruby's commitment to developer happiness. Code should read naturally
and reward the writer. The following features are preserved from Ruby with this in mind:

- **Optional parentheses** — `puts "hello"` is valid alongside `puts("hello")`
- **Everything is an expression** — `if/else`, `case/when`, blocks all return values
- **Postfix conditionals** — `return if invalid?`, `log message unless quiet?`
- **`?` and `!` method naming** — `valid?`, `save!` are idiomatic
- **Fluent chaining** — APIs are designed to chain naturally
- **Enumerable builtins** — `map`, `select`, `reduce`, `any?`, `all?` etc. are built in
- **Truthiness** — only `nil` and `false` are falsy. Conditions must be `Bool` or
  nullable; `if "hello"` is a compile error
- **String interpolation** — `"Hello, #{name}!"`
- **Symbols** — `:role`, `:name` as lightweight identifiers
- **Destructuring** — `a, b = [1, 2]`, `first, *rest = array`

## .NET Naming Interop

Amethyst method names are mangled for .NET consumers:

- `name?` methods return `Bool` unless annotated otherwise, and compile as `IsName`
  (strip `?`, prefix `Is`). Names that already start with `has`, `can`, `should`,
  `will`, `must` or `needs` keep that prefix instead: `has_error?` compiles as
  `HasError`
- `name!` methods compile as `Name` (strip `!`) when no `name` method exists
- If `name!` and `name` both exist, the compiler emits an error — the user must
  resolve the collision manually with `@[Alias("...")]`

## Status

This specification is a work in progress. Sections marked `[TBD]` are not yet decided.

:::tip[A note on sobriety]
"Amethyst" comes from the Greek _amethystos_, "not intoxicated". The ancient Greeks believed the stone prevented drunkenness. We make no such promises about the compiler, though it does try very hard to stop you doing things you'll regret.
:::

## Contents

- [Types](types.md)
- [Enums](enums.md)
- [Structs](structs.md)
- [Methods](methods.md)
- [Blocks and Closures](closures.md)
- [Attributes](attributes.md)
- [Classes](classes.md)
- [Modules](modules.md)
- [Error Handling](error-handling.md)
- [Control Flow](control-flow.md)
- [.NET Interop](interop.md)
- [Metaprogramming](metaprogramming.md)
- [Project System](project-system.md)
- [Standard Library](standard-library.md)
- [Variables and Constants](variables.md)
- [Destructuring](destructuring.md)
- [Literals](literals.md)
- [Attribute Macros](attribute-macros.md) *(deferred)*
- [Formatting](formatting.md) *(deferred — `am fmt` not yet implemented)*
