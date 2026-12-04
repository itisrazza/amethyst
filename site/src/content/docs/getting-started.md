---
title: Getting started
description: Build the Amethyst compiler and run your first program.
---

:::caution[Preview]
Amethyst is under construction. The compiler currently handles top-level methods, classes
with properties and instance methods, conditionals and loops. Anything it cannot compile
yet is reported as an `AM4001` error rather than silently miscompiled. The
[language reference](reference/overview.md) describes the full design.
:::

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- Git

## Install the compiler

There are no packaged releases yet, so build `am` from source:

```bash
git clone https://github.com/itisrazza/amethyst.git
cd amethyst
dotnet build
```

Then make the `am` command available by adding an alias to your shell profile, pointing
at your clone:

```bash
alias am='dotnet run --no-build --project ~/amethyst/src/Amethyst.Compiler.Cli --'
```

## Hello, world

Tradition demands it, and who are we to argue with tradition. Programs start at a
top-level `main` method. Create `hello.am`:

```amethyst title="hello.am"
def main: Void
  puts "Hello, world!"
end
```

Compile and run it in one step:

```bash
am run hello.am
```

```text
Hello, world!
```

## A first class

```amethyst title="greeter.am"
class Greeter
  property name: String

  def initialize(name: String): Void
    @name = name
  end

  def greet: Void
    puts "Hi, #{name}!"
  end
end

def main: Void
  Greeter.new("Ada").greet
end
```

- `property name: String` declares the `@name` instance variable with a getter and a
  setter. See [Classes](reference/classes.md).
- `initialize` is the constructor, called by `Greeter.new`.
- `"Hi, #{name}!"` interpolates; inside the class, `name` reads the property.
- Parentheses are optional when a method takes no arguments.

```bash
am run greeter.am
```

```text
Hi, Ada!
```

## Check without running

`am check` lexes, parses and type-checks a file without compiling it. It's a
pessimist, so that production can be an optimist:

```amethyst title="oops.am"
def main: Void
  var count: Int = "three"
end
```

```bash
am check oops.am
```

```text
oops.am:2:3: error [AM3002] Type mismatch: expected 'Int', got 'String'
```

Diagnostic codes tell you which stage reported the problem:

| Codes | Stage |
|---|---|
| `AM1xxx` | Lexer |
| `AM2xxx` | Parser |
| `AM3xxx` | Type checker |
| `AM4xxx` | Code generation |

## Build an executable

`am build` compiles to a .NET assembly next to the source file, along with the
`runtimeconfig.json` that `dotnet` needs to run it:

```bash
am build hello.am            # writes hello.dll
am build hello.am -o app.dll # or choose the output path
dotnet hello.dll
```

Congratulations: you've written .NET without opening Visual Studio. Treat yourself.

## Next steps

- Read the [language overview](reference/overview.md) for the design goals and ethos.
- Coming from another language? There are guides for
  [C#](for-csharp-developers.mdx), [F#](for-fsharp-developers.mdx),
  [Visual Basic](for-visual-basic-developers.mdx), [Java](for-java-developers.mdx),
  [Kotlin](for-kotlin-developers.mdx), [Python](for-python-developers.mdx),
  [Ruby](for-ruby-developers.mdx) and [Crystal](for-crystal-developers.mdx) developers.
- [Type-safe builders](guides/type-safe-builders.md) shows how to write Ruby-style DSLs
  the compiler can check.
- [Amethyst on the Rocks](packages/rocks/index.md) is the web framework, if you're feeling
  thirsty.
- [Types](reference/types.md), [Methods](reference/methods.md) and
  [Blocks and Closures](reference/closures.md) cover the everyday parts of the language.
- The [API reference](api/index.md) documents the libraries every Amethyst program can use.
