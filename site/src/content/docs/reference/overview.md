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

Amethyst method names are mangled for .NET consumers, following .NET's own naming
habits where one exists.

### `?` methods

`name?` methods return `Bool` unless annotated otherwise. The compiled name depends
on the return type:

| Return type | Compiled name | Example |
|---|---|---|
| `Bool` | `IsName` | `valid?` → `IsValid` |
| `T?` | `NameOrDefault` | `first?` → `FirstOrDefault` |
| Anything else | `NameQuestion` | `size?` → `SizeQuestion` |

For `Bool` returns, names that already start with `has`, `can`, `should`, `will`,
`must` or `needs` keep that prefix instead of gaining `Is`: `has_error?` compiles as
`HasError`.

### `!` methods

`!` marks one of two things: a method that raises instead of returning `nil` or
`false`, or a method that changes its receiver in place instead of returning a new
value. A `name!` with no matching `name` compiles as `Name`. When both exist, the
compiler picks the names from their return types, checking these rules in order:

| Pair | Rule | Compiled names |
|---|---|---|
| Raises | `name` returns `T?` or `Bool`, and `name!` returns `T` or `Void` | `name` → `TryName`, `name!` → `Name` |
| In place | `name!` returns `Void` | `name` → `Name`, `name!` → `NameInPlace` |
| Neither | — | `name` → `Name`, `name!` → `NameBang` |

```amethyst
def find(id: Int): User?   # TryFind
def find!(id: Int): User   # Find

def sort: Array[T]         # Sort
def sort!: Void            # SortInPlace
```

In-place `!` methods return `Void`, unlike Ruby's, which return `nil` when nothing
changed.

### Protocols

A [protocol](modules.md#protocols) compiles to a .NET interface, and its name gains the
`I` prefix that .NET interfaces use:

| Amethyst | .NET |
|---|---|
| `protocol Shape` | `interface IShape` |
| `protocol Drawable[T]` | `interface IDrawable<T>` |

Going the other way, a .NET interface's name loses its `I` in Amethyst, so
`System.IDisposable` is [`Disposable`](standard-library.md#disposable). The original
name works too: `IDisposable` and `Disposable` are the same type.

When both names exist, such as in a .NET namespace with a `Shape` class and an `IShape`
interface, the exact name wins: `Shape` is the class and `IShape` is the interface.
After `implements`, which only accepts protocols, `Shape` still means `IShape`:

```amethyst
class Square
  implements Shape    # IShape, since the Shape class can't be implemented
end
```

#### Open Questions [TBD]

- How interfaces whose names don't start with `I` and a capital letter are named

`@[Alias("...")]` overrides any generated name.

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
