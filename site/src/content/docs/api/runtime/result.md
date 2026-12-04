---
title: Result[T, E]
description: Errors as values.
sidebar:
  order: 2
---

```amethyst
struct Amethyst::Runtime::Result[T, E]
```

Either a success value of type `T` or an error of type `E`. `Result` is an ordinary
generic struct with no special syntax. It is not part of the language specification;
Amethyst reports errors with [exceptions](../../reference/error-handling.md).

```amethyst
def divide(a: Int, b: Int): Result[Int, String]
  return Result[Int, String].error("division by zero") if b == 0
  Result[Int, String].ok(a / b)
end

puts divide(10, 2).unwrap       # 5
puts divide(1, 0).unwrap_or(0)  # 0
```

## Creating results

### `ok`

```amethyst
def self.ok(value: T): Result[T, E]
```

A successful result holding `value`.

### `error`

```amethyst
def self.error(error: E): Result[T, E]
```

A failed result holding `error`.

## Inspecting results

### `ok?`

```amethyst
def ok?: Bool
```

`true` when the result holds a value.

### `error?`

```amethyst
def error?: Bool
```

`true` when the result holds an error.

## Extracting values

### `unwrap`

```amethyst
def unwrap: T
```

The value. Raises [`ResultUnwrapException`](#resultunwrapexception) if the result is
an error.

### `unwrap_or`

```amethyst
def unwrap_or(default_value: T): T
```

The value, or `default_value` if the result is an error.

### `unwrap_error`

```amethyst
def unwrap_error: E
```

The error. Raises [`ResultUnwrapException`](#resultunwrapexception) if the result is ok.

### `to_s`

```amethyst
def to_s: String
```

`"Ok(value)"` or `"Error(error)"`.

## `ResultUnwrapException`

```amethyst
class Amethyst::Runtime::ResultUnwrapException < Exception
```

Raised by `unwrap` and `unwrap_error` when called on the wrong kind of result. The
message includes the value or error that was present.
