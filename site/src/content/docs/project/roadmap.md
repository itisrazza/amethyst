---
title: Roadmap
description: What's being built, what's next, and what's waiting.
sidebar:
  order: 2
---

The [language reference](../reference/overview.md) describes the whole language. This
page tracks how much of it the compiler actually understands. There are no dates. There
is no team to hold to them.

## Now

Teaching the compiler the parts of the language that are already specified. The lexer
and parser handle most of the grammar. The type checker and IL emitter cover:

- Top-level methods, including `main`
- Classes with `property`, `initialize` and instance methods
- Local variables, `Int`, `Long`, `Float`, `Bool` and `String`, with numeric widening
- Arithmetic and comparison operators, and string concatenation and interpolation
- `if`, `unless`, `while`, `until`, `loop`, postfix `if`/`unless`, and `return`
- `puts` and `print`

Anything outside that list is reported as an `AM4001` error. The
[changelog](changelog.md#known-issues) lists the known bugs.

## Next

Everything else the reference specifies, roughly in the order a real program needs it:

- Local variables with type annotations, compound assignment (`+=`), the ternary
  operator, and short-circuiting `&&` and `||`
- Reading and writing properties from outside their class
- Arrays, hashes, ranges, tuples and symbols
- `case`/`when`, `for`, `break` and `next`
- Blocks, lambdas and `yield`, including non-local `return`
- Keyword, default and variadic parameters
- Inheritance, protocols, mixins, extensions and generics
- Exceptions: `raise`, `begin`/`rescue`/`ensure` and inline `rescue`
- Enums and structs
- Calling .NET types and libraries
- `async` and `await`
- Using [`Amethyst.Runtime`](../api/index.md) in emitted code, including its attributes

## Later

- [`Amethyst.Core`](../api/core/enumerable.md): `Enumerable[T]`, the Kernel methods and
  String extensions. The project exists but has no code yet.
- [`Amethyst.Test`](../api/test/overview.md), the testing framework. Also an empty
  project.
- The [project system](../reference/project-system.md): `project.am`, multiple files and
  NuGet packages with `am add`
- Packaged releases, so you don't have to build `am` from source
- The open questions marked `[TBD]` in the reference, such as
  [pointer syntax](../reference/types.md#pointers), `**kwargs` and range element types

## Once I'm sober

Deferred on purpose. Given the name, this should be any day now.

- Pattern matching in `case`/`when`
- A concurrency model (threads, fibers, channels)
- [Attribute macros](../reference/attribute-macros.md)
- [Module hooks](../reference/metaprogramming.md)
- [`am fmt`](../reference/formatting.md), the formatter
- A language server, for editor support
- [Amethyst on the Rocks](../packages/rocks/index.md), the web framework
