---
title: "Error Handling"
sidebar:
  order: 9
---

Amethyst uses Ruby's `raise`/`rescue`/`else`/`ensure` model, backed by .NET exceptions.
All exception classes inherit from `System.Exception` and follow .NET naming conventions
— ending in `Exception`.

## Basic Structure

```amethyst
begin
  risky_method
rescue IOException => e
  puts e.message
else
  puts "no error raised"  # runs only when no exception is raised
ensure
  cleanup                 # always runs, with or without an exception
end
```

The four clauses in order:

| Clause | When it runs |
|---|---|
| `begin` | Always |
| `rescue` | When a matching exception is raised |
| `else` | When no exception is raised |
| `ensure` | Always, after everything else |

## Multiple Rescue Clauses

```amethyst
begin
  parse_file(path)
rescue FileNotFoundException => e
  log "file not found: #{e.message}"
rescue ParseException => e
  log "parse error: #{e.message}"
  retry                              # retry the begin block
end
```

:::tip[About `retry`]
`retry` runs the `begin` block again. Put a limit on it. Your log files have feelings.
:::

## Inline Rescue

For simple fallbacks on a single expression:

```amethyst
value = risky_method rescue default_value
```

## Raising Exceptions

```amethyst
raise "something went wrong"                       # raises RuntimeException
raise ParseException, "unexpected token at #{line}" # syntactic sugar for .new(message)
raise ParseException.new("unexpected token at #{line}")  # explicit form
raise                                              # re-raises current exception
```

## Defining Exceptions

```amethyst
class ParseException < Exception
  def initialize(@line: Int, @message: String)
  end
end
```

## `!` Method Convention

Methods ending in `!` signal that they raise on failure rather than returning a
safe/nil value. The non-`!` variant should return `Nil` or a `Result` type instead:

```amethyst
def save(): Bool          # returns false on failure
def save!(): Void         # raises SaveException on failure
```

## Result Type

`Result[T, E]` is available in the standard library as an alternative errors-as-values
approach. It has no special language syntax — it is an ordinary generic type:

```amethyst
def parse(input: String): Result[Int, ParseException]

result = parse("42")
value = result.unwrap          # raises if error
value = result.unwrap_or(0)    # default if error
value = result rescue 0        # inline fallback
```
