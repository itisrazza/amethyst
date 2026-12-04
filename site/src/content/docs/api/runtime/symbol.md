---
title: Symbol
description: Lightweight interned identifiers.
sidebar:
  order: 1
---

```amethyst
class Amethyst::Runtime::Symbol
```

A lightweight, interned identifier. Every [symbol literal](../../reference/literals.md#symbols)
such as `:name` compiles to a `Symbol`, and symbols with the same name are always the same
instance, so comparing them is a reference check.

```amethyst
role = :admin
puts role          # :admin
puts role.name     # admin
puts role == :admin
```

## Members

### `name`

```amethyst
getter name: String
```

The symbol's name, without the leading `:`.

### `==`

```amethyst
def ==(other: Symbol?): Bool
```

`true` when both sides are the same symbol. Because symbols are interned, this never
compares strings.

### `to_s`

```amethyst
def to_s: String
```

The symbol as written in source, e.g. `":admin"`.

## From C\#

C# code creates symbols with the static `Symbol.For` method, which returns the canonical
instance for a name:

```csharp
var admin = Amethyst.Runtime.Symbol.For("admin");
```
