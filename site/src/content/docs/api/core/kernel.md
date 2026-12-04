---
title: Kernel
description: Methods available everywhere without an import.
sidebar:
  order: 2
  badge: { text: Proposed, variant: caution }
---

:::caution[Proposed API]
`Amethyst.Core` is not implemented yet; the compiler currently provides `puts` and `print`
directly. The method names come from the
[standard library specification](../../reference/standard-library.md#kernel-methods);
the signatures are drafts.
:::

```amethyst
mixin Amethyst::Kernel
```

`Amethyst::Kernel` is mixed into every object, so its methods can be called anywhere
without a receiver or an import. To add your own globally available methods, see
[Extending the Kernel](../../reference/standard-library.md#extending-the-kernel).

### `puts`

```amethyst
def puts(value: Any): Void
def puts: Void
```

Writes `value` followed by a newline. Strings are written as-is; anything else is
converted with `to_s`. With no argument, writes an empty line.

### `print`

```amethyst
def print(value: Any): Void
```

Like `puts`, without the trailing newline.

### `p`

```amethyst
def p(value: Any): Void
```

Writes a developer-oriented representation of `value`, e.g. strings with their quotes.

### `pp`

```amethyst
def pp(value: Any): Void
```

Like `p`, formatted across multiple lines for nested collections.

### `rand`

```amethyst
def rand(n: Int): Int
```

A random integer from `0` up to, but not including, `n`.

### `sleep`

```amethyst
def sleep(seconds: Float): Void
```

Pauses the current thread for `seconds`.
