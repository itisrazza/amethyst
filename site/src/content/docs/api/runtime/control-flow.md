---
title: Control-flow exceptions
description: How non-local return and break leave a block.
sidebar:
  order: 4
---

A `return` or `break` inside a block exits the method that called the block, not just
the block itself (see [Return Semantics](../../reference/closures.md#return-semantics)).
The compiler implements this with two exceptions. They are an implementation detail of
emitted code, documented here for anyone reading the IL or calling Amethyst methods that
take blocks from C#.

Each method that yields to a block gets a compiler-assigned `target_id`. The yield site
catches only the exception carrying its own ID, so nested yields unwind to the right
method.

### `ControlFlowReturnException`

```amethyst
class Amethyst::Runtime::ControlFlowReturnException < Exception
  getter target_id: Int
  getter value: Any?
end
```

Raised by `return` inside a block. `value` is the value being returned, or `nil` for a
`Void` method.

### `ControlFlowBreakException`

```amethyst
class Amethyst::Runtime::ControlFlowBreakException < Exception
  getter target_id: Int
  getter value: Any?
end
```

Raised by `break` inside a block. `value` is the value passed to `break`, if any.
