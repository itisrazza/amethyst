# Methods

## Definition

```ruby
def method_name(params): ReturnType
  # body
end
```

Return type is inferred when omitted. Annotating it enforces a specific API/ABI.

## Implicit Return

The last evaluated expression in a method body is its return value. An explicit
`return` is not required:

```ruby
def double(x: Int): Int
  x * 2
end

def greet(name: String): String
  greeting = "Hello"
  "#{greeting}, #{name}!"   # last expression — implicitly returned
end
```

An empty method body implicitly returns `nil`.

### Return Type Annotation Warning

The return type is inferred from the body when omitted. For `private` methods this
is always fine — the inferred type is used silently:

```ruby
private def helper(x: Int)
  x * 2    # inferred as Int, no warning
end
```

For `public` methods, omitting the return type annotation produces a compiler
warning. Public methods form an API contract, and an unannotated return type can
change silently as the body evolves:

```ruby
def double(x: Int)       # warning: public method is missing a return type annotation
  x * 2
end

def double(x: Int): Int  # ok
  x * 2
end
```

`protected` and `internal` methods are also warned — they are part of the
contract for subclasses and assembly consumers respectively.

The warning is resolved by adding a return type annotation. There is no opt-out
directive.

## Parameter Kinds

Parameters must appear in this order:
1. Positional arguments
2. Keyword arguments
3. Variadic arguments

### Positional Arguments

```ruby
def greet(name: String, age: Int): String
```

### Keyword Arguments

Double colon (`::`) marks a keyword argument. Keyword arguments must be passed by name
at the call site.

```ruby
def create(name:: String, role:: String): User
```

### Keyword Arguments with Defaults

```ruby
def create(name:: String, dob:: Date = Date.now): User
```

### Variadic Positional (`*args`)

Captures remaining positional arguments as an `Array[T]`:

```ruby
def log(*args: String): Void
```

### Variadic Keyword (`**kwargs`)

Captures remaining keyword arguments as `IDictionary[Symbol, Any]`:

```ruby
def log(**kwargs): Void
```

### Full Example

```ruby
def foo(x: Int, name:: String, dob:: Date = Date.now, *args: String, **kwargs): String
```

## Call Site

```ruby
greet("Alice", 30)
create(name: "Alice", role: "admin")
foo(42, "extra1", "extra2", name: "Alice", dob: Date.parse("1990-01-01"), theme: "dark")
```

### Splatting at the Call Site

An array can be expanded into positional arguments with `*`:

```ruby
args = ["Alice", 30]
greet(*args)            # same as greet("Alice", 30)
```

A hash can be expanded into keyword arguments with `**`:

```ruby
opts = { name: "Alice", role: "admin" }
create(**opts)          # same as create(name: "Alice", role: "admin")
```

Both can be combined with regular arguments. The splat must appear after any
regular positional arguments and before keyword arguments:

```ruby
prefix = [42]
extras = ["extra1", "extra2"]
kw     = { theme: "dark" }

foo(*prefix, *extras, name: "Alice", **kw)
```

**Type constraints:**
- `*array` — the array's element type must be compatible with the expected positional parameter types. The compiler checks this statically where the type is known.
- `**hash` — the hash must be `Hash[Symbol, T]`. The compiler checks key/value compatibility against the method's keyword parameters where possible; unmatched keys flow into `**kwargs` if the method declares one.

## Aliases

Methods can have multiple names via `alias`. Amethyst adopts Ruby's convention of
providing multiple spellings for the same method:

```ruby
alias responds_to?, respond_to?   # new name first, original second
alias collect, map
```

The `@[Alias]` attribute provides the same at the .NET level, useful when the canonical
name needs to differ from the compiled name:

```ruby
@[Alias("respond_to?")]
def responds_to?(name: Symbol): Bool
end
```

Both spellings are valid in Amethyst code. The alias compiles to a delegating method
in IL, carrying `@[AmethystName]` for round-trip resolution.

## Compiler Representation

Behind the scenes, argument kinds are tracked via internal attributes applied by the
compiler:

- Positional args: `@[AnonymousArgumentAttribute]`
- Keyword args: `@[KeywordArgumentAttribute]`

These are not written by the user.
