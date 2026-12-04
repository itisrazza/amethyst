---
title: "Modules"
sidebar:
  order: 8
---

Ruby's `module` keyword does three jobs. Amethyst gives each its own keyword:
namespaces, protocols and mixins. Extensions, which stand in for Ruby's open classes,
are also covered here.

## Namespaces

Namespaces group classes, constants, and methods. Declared with `namespace`, imported
with `use`.

```amethyst
# File-scoped — applies to the entire file, no block needed
namespace MyApp::Models

# Block-scoped — explicit grouping within a file
namespace MyApp::Models do
  class User
  end

  class Post
  end
end
```

### Importing

```amethyst
use System::Text::Json
use MyApp::Models
```

### Namespace Separator

`::` is used to reference types across namespaces in expression and type position:

```amethyst
MyApp::Models::User.new
```

In parameter declarations, the first `::` after a name is the keyword argument marker;
subsequent `::` are namespace separators:

```amethyst
def create(user:: MyApp::Models::User): Void
#               ^^ keyword arg    ^^ namespace lookup
```

The parser disambiguates by context (parameter declaration vs expression).

---

## Protocols

Protocols are pure contracts with optional default implementations, equivalent to C#
interfaces. Methods without a body must be implemented by the conforming type.
A protocol compiles to a .NET interface whose name has an `I` prefix: `Comparable[T]`
is `IComparable<T>` to C#. See [.NET Naming Interop](overview.md#protocols).

```amethyst
protocol Comparable[T]
  def <=>(other: T): Int        # no body — must be implemented

  def <(other: T): Bool         # default implementation
    (self <=> other) < 0
  end

  def >(other: T): Bool
    (self <=> other) > 0
  end
end
```

### Implementing a Protocol

```amethyst
class Temperature
  implements Comparable[Temperature]

  getter value: Float

  def <=>(other: Temperature): Int
    @value <=> other.value
  end
end
```

Multiple protocols:

```amethyst
class User
  implements Comparable[User], Serializable
end
```

### Protocol Composition

```amethyst
protocol Hashable
  def hash: Int
end

protocol HashableComparable[T]
  implements Comparable[T]
  implements Hashable
end
```

---

## Mixins

Mixins are reusable behavior with implementation that can be included into classes.
Unlike protocols, mixins can declare requirements — methods the including class must
provide. Both `requires` and `abstract` are accepted; they are equivalent.

```amethyst
mixin Enumerable[T]
  requires def each(&block: (T) -> Void): Void   # including class must implement this — `abstract` is also accepted

  def map[R](&block: (T) -> R): Array[R]
    result = [] of R
    each { |item| result << block.call(item) }
    result
  end

  def select(&block: (T) -> Bool): Array[T]
    result = [] of T
    each { |item| result << item if block.call(item) }
    result
  end

  def any?(&block: (T) -> Bool): Bool
    each { |item| return true if block.call(item) }
    false
  end
end
```

### Including a Mixin

```amethyst
class NumberList
  include Enumerable[Int]

  def each(&block: (Int) -> Void): Void
    @items.each(&block)
  end
end
```

Multiple mixins:

```amethyst
class User
  include Timestamps, Searchable
end
```

### Extending a Class with a Mixin

`extend` adds a mixin's methods as **class methods** rather than instance methods.
`include` and `extend` can be used together:

```amethyst
mixin Searchable[T]
  def search(query: String): Array[T]
    # ...
  end
end

mixin Timestamps
  property created_at: DateTime
  property updated_at: DateTime
end

class User
  extend Searchable[User]   # adds search as a class method
  include Timestamps        # adds created_at/updated_at as instance fields
end

User.search("alice")   # class method — from extend
user.created_at        # instance method — from include
```

Multiple mixins can be extended at once:

```amethyst
class User
  extend Searchable[User], Auditable
end
```

### `extend self`

`extend self` inside a mixin makes all of the mixin's own methods available as
class-level methods on itself — useful for utility mixins that can be called
directly or included into a class:

```amethyst
mixin MathUtils
  extend self

  def clamp(value: Float, min: Float, max: Float): Float
    value < min ? min : (value > max ? max : value)
  end
end

MathUtils.clamp(1.5, 0.0, 1.0)   # called directly

class Renderer
  include MathUtils
  # clamp is now an instance method too
end
```

### Mixin vs Protocol

| | Protocol | Mixin |
|---|---|---|
| Keyword | `protocol` | `mixin` |
| Included with | `implements` | `include` |
| Extended with | — | `extend` |
| Default implementation | Yes (optional) | Yes |
| Requirements | Implicit (no body) | `requires def` |
| Can have state | No | Yes |

:::tip[Retirement]
Ruby's `module` used to do three jobs. Amethyst gave each job its own keyword, and `module` retired somewhere warm.
:::

---

## Extensions

Extensions add methods to existing types without subclassing or modifying the original
definition. Extension methods are statically resolved at compile time.

```amethyst
extension class String
  def palindrome?: Bool
    self == self.reverse
  end

  def word_count: Int
    self.split(" ").length
  end
end

extension class Array[T]
  def second: T?
    self.size > 1 ? self[1] : nil
  end
end
```

Extensions are visible within the file or namespace where they are defined, and can be
imported with `use`.
