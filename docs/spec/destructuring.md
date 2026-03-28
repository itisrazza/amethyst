# Destructuring

## Basic Multiple Assignment

```ruby
a, b = [1, 2]
a, b = b, a        # swap — RHS is evaluated before assignment
```

## Splat

`*` captures zero or more remaining values into an array. At most one splat is
allowed per pattern, and it can appear in any position:

```ruby
first, *rest        = [1, 2, 3, 4]   # first = 1,    rest = [2, 3, 4]
*init, last         = [1, 2, 3, 4]   # init = [1, 2, 3], last = 4
first, *middle, last = [1, 2, 3, 4]  # first = 1, middle = [2, 3], last = 4
```

## Discarding Values

`_` in a destructuring target position is a discard — it accepts a value but does
not create a binding. Multiple `_` in the same pattern are independent discards:

```ruby
_, second, _ = [1, 2, 3]    # only second is bound
first, _ = some_pair
```

## `_` as Last Result

Outside of a destructuring target, `_` holds the result of the last evaluated
expression. This is useful in REPL sessions and scripts:

```ruby
1 + 2          # => 3
_ * 4          # => 12

users.select(&:active?)
_.map(&:name)  # chains off the last result
```

The two meanings are unambiguous by position — assignment target vs expression.

## Type Annotations

Destructuring targets can carry type annotations:

```ruby
a: Int, b: String = some_method
first: User, *rest: User = users
```

## Nested Destructuring

```ruby
a, (b, c) = [1, [2, 3]]     # a = 1, b = 2, c = 3
```

## Hash / Keyword Destructuring

```ruby
{ name:, age: } = user      # binds name and age from a Hash or deconstructable object
{ name: n, age: a } = user  # bind to different local names
```

## `var` with Destructuring

`var` applies to all targets in a destructuring pattern, creating new bindings that
shadow any existing variables:

```ruby
var a, b = new_values   # both a and b shadow any existing a, b
```

## Custom Deconstruct

Any class can support destructuring by defining `deconstruct` (array-style) and/or
`deconstruct_keys` (hash-style). These compile to .NET's `Deconstruct` convention:

```ruby
class Point
  def initialize(@x: Int, @y: Int)
  end

  def deconstruct(): Array[Int]
    [@x, @y]
  end

  def deconstruct_keys(*keys: Symbol): Hash[Symbol, Int]
    { x: @x, y: @y }
  end
end

point = Point.new(3, 7)

x, y = point              # calls deconstruct — x = 3, y = 7
{ x:, y: } = point        # calls deconstruct_keys
```

## Block Parameter Destructuring

```ruby
[[1, 2], [3, 4]].each do |(a, b)|
  puts "#{a} and #{b}"
end

{ name: "Alice", role: :admin }.each do |(key, value)|
  puts "#{key}: #{value}"
end
```

## Tuple Types

`Tuple[T1, T2, ...]` maps to .NET `ValueTuple` and supports destructuring natively:

```ruby
pair: Tuple[String, Int] = ("Alice", 30)
name, age = pair
```
