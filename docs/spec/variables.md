# Variables and Constants

## Local Variables

Variables are declared by assignment. Types are inferred by default:

```ruby
name = "Alice"        # String, inferred
age  = 30             # Int, inferred
```

Explicit type annotations use `: Type` after the name:

```ruby
name: String = "Alice"
count: Int   = 0
```

### Scoping Rules

Assignment to an unknown name creates a new variable in the current scope:

```ruby
x = 10        # x created in local scope
```

Assignment to a known name reassigns the existing variable, regardless of which
scope it lives in:

```ruby
x = 10

if condition
  x = 20    # reassigns outer x
end

puts x      # 20
```

### Shadowing with `var`

`var` explicitly introduces a new binding in the current scope, shadowing any
existing variable of the same name. The outer binding is freed once no references
to it remain:

```ruby
x = 10

if condition
  var x = 20   # new binding — outer x is unchanged and can be freed here
end

puts x          # 10
```

`var` is also the mechanism for type reassignment — introducing a new binding with
a narrower or different type:

```ruby
value = get_value   # value: String?

if value
  var value = value.upcase   # new binding — value: String (non-nullable)
end
```

---

## Constants

Names written in `ALL_CAPS` are automatically treated as constants. The compiler
enforces this and promotes the value to a `readonly` field or compile-time constant
in the IL:

```ruby
MAX_RETRIES = 3
DEFAULT_TIMEOUT = 30.0
APP_NAME = "Amethyst"
```

Constants must be assigned at declaration. Reassignment is a compile error:

```ruby
MAX_RETRIES = 5   # compile error — MAX_RETRIES is a constant
```

Constants are scoped to their enclosing namespace, class, or module. Top-level
constants are accessible from anywhere.

### Compile-Time vs Runtime Constants

The compiler promotes to a compile-time constant (`const` in IL) when the value is
a literal. Otherwise it becomes a `static readonly` field:

```ruby
MAX_SIZE = 100          # const int MAX_SIZE = 100
PREFIX   = compute()    # static readonly string PREFIX = compute()
```
