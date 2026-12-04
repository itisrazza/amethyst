---
title: "Structs"
sidebar:
  order: 3
---

Structs are value types — they are copied on assignment and stored on the stack.
They map directly to .NET `struct` and are intended for small, simple data
containers.

## Definition

Fields are declared directly in the struct body with a name and type. Methods are
defined with `def`:

```amethyst
struct Point
  x: Float
  y: Float

  def distance_to(other: Point): Float
    Math.sqrt((x - other.x) ** 2 + (y - other.y) ** 2)
  end
end
```

Fields are `public` by default.

## Construction

A constructor is auto-generated from the declared fields in order. Both positional
and keyword forms are accepted:

```amethyst
p = Point.new(1.0, 2.0)
p = Point.new(x: 1.0, y: 2.0)
```

A custom `initialize` can be provided to add validation or derived setup:

```amethyst
struct Percentage
  value: Float

  def initialize(value: Float)
    raise ArgumentException, "out of range" if value < 0.0 || value > 100.0
    @value = value
  end
end
```

## Protocols

Structs can implement protocols:

```amethyst
struct Temperature
  implements Comparable[Temperature]

  value: Float

  def <=>(other: Temperature): Int
    value <=> other.value
  end
end
```

## Restrictions

- Structs cannot inherit from other structs or classes.
- Structs cannot be used as a base type.
- Mixins cannot be included in structs.
- Structs cannot be `abstract`.

:::tip[No family trees]
Structs can't inherit. They're value types: they have values, not ancestors.
:::

## .NET Interop

Amethyst structs compile to .NET `struct` types and are fully usable from C#:

```amethyst
struct Point
  x: Float
  y: Float
end
```

C# sees:

```csharp
public struct Point {
  public double X;
  public double Y;
}
```
