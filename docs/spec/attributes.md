# Attributes

Attributes annotate methods, classes, fields, and properties. They map directly to
.NET attributes in the compiled output.

## Syntax

```ruby
@[AttributeName]
@[AttributeName(arg1, arg2)]
@[AttributeName(named_arg: value)]
```

## Usage

### On methods

```ruby
@[HttpGet("/users")]
def index(): Array[User]
end
```

### On classes

```ruby
@[Serializable]
class User
end
```

### On properties and fields

```ruby
class User
  @[Column("user_name")]
  property name: String

  @[NotMapped]
  getter display_name: String
end
```

### Multiple attributes

Stack on separate lines:

```ruby
@[HttpGet]
@[Route("/users")]
def index(): Array[User]
end
```

---

## Defining Custom Attributes

Custom attributes are classes that inherit from `Attribute` (an alias for
`System::Attribute`). The class name must end in `Attribute` by convention — the
suffix is optional when using `@[...]`:

```ruby
class RouteAttribute < Attribute
  property path: String
  property method: Symbol = :get

  def initialize(@path: String, method:: Symbol = :get)
    @method = method
  end
end

# Used without the Attribute suffix:
@[Route("/users", method: :post)]
def create(): User
end
```

The compiler enforces that attribute classes:
- Inherit from `Attribute`
- End in `Attribute`
- Only use types that are valid as .NET attribute arguments (primitives, `String`,
  `Symbol`, `Type`, and arrays of these)

---

## .NET Interop

Attributes compile directly to .NET `System.Attribute` subclasses. Any .NET attribute
can be used in Amethyst code, and Amethyst-defined attributes are usable from C#.
The `Attribute` suffix is preserved in the compiled IL.
