---
title: Compiler attributes
description: Attributes the compiler applies to emitted IL.
sidebar:
  order: 3
---

The compiler applies these [attributes](../../reference/attributes.md) to the IL it
emits, so that C# tooling and the Amethyst compiler itself can recover Amethyst-specific
information from compiled assemblies. You rarely write them by hand.

### `AmethystName`

```amethyst
@[AmethystName(original_name: String)]
```

Records the original Amethyst name of a member whose .NET name was transformed, such as
`valid?` emitted as `IsValid`. Applies to methods, types, properties and fields.

### `AnonymousArgument`

```amethyst
@[AnonymousArgument]
```

Marks a parameter as positional (`name: Type`): no label at call sites.

### `KeywordArgument`

```amethyst
@[KeywordArgument]
```

Marks a parameter as a keyword argument (`name:: Type`): the label is required at call
sites. See [Parameter Kinds](../../reference/methods.md#parameter-kinds).

### `AmethystEnumData`

```amethyst
@[AmethystEnumData(tag_enum_type: Type)]
```

Marks the generated data class of a [complex enum](../../reference/enums.md).
`tag_enum_type` is the paired tag enum.

### `AmethystEnumTag`

```amethyst
@[AmethystEnumTag(data_class_type: Type)]
```

Marks the integer tag enum of a complex enum. `data_class_type` is the paired data class.

### `AmethystAsync`

```amethyst
@[AmethystAsync]
```

Marks an `async` method. Its IL return type is `Task<T>`, while its Amethyst signature
declares the unwrapped `T`.
