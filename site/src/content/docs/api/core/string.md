---
title: String extensions
description: Amethyst additions to System.String.
sidebar:
  order: 3
  badge: { text: Proposed, variant: caution }
---

:::caution[Proposed API]
`Amethyst.Core` is not implemented yet, and its String extensions are `[TBD]` in the
[standard library specification](../../reference/standard-library.md#string-extensions).
:::

Amethyst's `String` is .NET's `System.String`, and every .NET member is available under
its [snake_case name](../../reference/interop.md):

```amethyst
title = "  Hello, World  ".trim
puts title.to_upper             # HELLO, WORLD
puts title.starts_with("Hello") # True
puts title.length               # 12
```

`Amethyst.Core` will add Ruby-style conveniences on top of this through an
[extension class](../../reference/modules.md).
