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

Most of the language the reference specifies now compiles and runs: classes, structs,
protocols, mixins, generics, blocks and closures, collections, exceptions, enums, .NET
interop and more. The [changelog](changelog.md#compiler) lists it all. Every example
in the repository runs and prints what it says it will.

Work in progress:

- Real `async`: methods currently run synchronously
- Enforcing `private` and `protected` at call sites
- Applying the compiler's own [attributes](../api/runtime/attributes.md) to emitted
  code, so C# tooling can see the original Amethyst names
- Including `Enumerable[T]` in Amethyst types

Anything the compiler can't handle yet is reported as an `AM4001` error. The
[changelog](changelog.md#known-issues) lists the known bugs.

## Next

- The [project system](../reference/project-system.md): `project.am`, multiple files and
  NuGet packages with `am add`
- [`Amethyst.Test`](../api/test/overview.md), the testing framework. Still an empty
  project.
- The rest of [`Amethyst.Core`](../api/core/enumerable.md)

## Later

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
