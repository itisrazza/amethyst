---
title: API reference
description: The libraries that ship with Amethyst.
sidebar:
  label: Overview
---

Amethyst ships three libraries:

| Library | Contents | Linked | Status |
|---|---|---|---|
| `Amethyst.Runtime` | Types and attributes the compiler relies on: [`Symbol`](runtime/symbol.md), [`Result[T, E]`](runtime/result.md), [compiler attributes](runtime/attributes.md), [control-flow exceptions](runtime/control-flow.md) | Always | Library implemented; compiler support pending |
| `Amethyst.Core` | Extensions to the .NET class library: the [`Enumerable[T]`](core/enumerable.md) mixin, [Kernel methods](core/kernel.md), [String extensions](core/string.md) | By default | Proposed |
| `Amethyst.Test` | An RSpec-inspired [testing framework](test/overview.md) with [matchers](test/matchers.md) | `am add Amethyst.Test` | Proposed |

The `Amethyst.Runtime` types exist and can be used from C#, but the compiler doesn't use
them yet: symbol literals, `Result` and blocks don't compile today, and the compiler
doesn't apply these attributes to the code it emits.

The base protocols and mixins (`Comparable`, `Hashable`, `Equatable`, `DynamicMessages`)
are described in the [standard library specification](../reference/standard-library.md).

## Reading signatures

Signatures are written in Amethyst syntax. Every member is also callable from C# under
its .NET name, following the [naming rules](../reference/interop.md):

| Amethyst | .NET |
|---|---|
| `unwrap_or` | `UnwrapOr` |
| `ok?` | `IsOk` |
| `save!` | `Save` |
| `Result[T, E]` | `Result<T, E>` |
