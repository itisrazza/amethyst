---
title: Changelog
description: What changed in each release.
sidebar:
  order: 3
---

Releases are named after minerals, in alphabetical order.

## 0.1.0 "Agate" (unreleased)

The first release. Agate forms in
layers, slowly, inside volcanic rock. That seemed about right.

### Compiler

- A lexer and parser for most of the grammar in the
  [language reference](../reference/overview.md)
- A type checker for local variables, top-level methods, classes with properties,
  operators and conditions
- An IL emitter for:
  - top-level methods, including `main`
  - classes with `property`, `initialize` and instance methods
  - `Int`, `Long`, `Float`, `Bool` and `String`, with numeric widening
  - arithmetic, comparisons, string concatenation and interpolation
  - `if`, `unless`, `while`, `until`, `loop`, postfix `if`/`unless` and `return`
  - `puts` and `print`
- Anything the emitter can't compile yet is reported as `AM4001`, and no assembly is
  written. It never guesses.

### Tools

- `am check` type-checks one or more files without building them
- `am build` compiles a single file to a .NET assembly
- `am run` compiles and runs a single file

### Libraries

- `Amethyst.Runtime`: [`Symbol`](../api/runtime/symbol.md),
  [compiler attributes](../api/runtime/attributes.md) and
  [control-flow exceptions](../api/runtime/control-flow.md). They're built, but the
  compiler doesn't use them yet.

### Platform

- Targets .NET 10

### Known issues

- `&&` and `||` evaluate both sides, so `false && check` still calls `check`.
- A local variable with a type annotation, such as `count: Int = 0`, is a parse error.
- The ternary operator, `cond ? a : b`, is a lexer error.
- Properties can't be read or written from outside their class.
- Array literals are typed as `Array[Any]`.
- A public method without a return type gets warning `AM3006`. The reference says this
  is allowed without a warning, and that the method returns `nil`.
- `break` and compound assignment (`+=`) aren't supported by the emitter.
- The numeric suffixes in the reference, such as `2L`, aren't lexed yet.
