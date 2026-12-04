# Examples

Small, self-contained Amethyst programs. Together they cover the whole
[language reference](../site/src/content/docs/reference/overview.md), one area per file.
Each is a single file with a `main` method and no dependencies beyond .NET itself.

Build and run one:

```bash
am build examples/hello.am
dotnet examples/hello.dll
```

or in one step:

```bash
am run examples/hello.am
```

The compiler is still catching up with the language, so most of these don't build yet.
The [roadmap](../site/src/content/docs/project/roadmap.md) tracks what does.

## Expected output

Each program ends with a comment block, starting at `# Expected output:`, that shows
exactly what it prints. Strip the leading `# ` from each line to get the expected
standard output. A line that is just `#` is an empty line.

## Contents

| File | Covers |
|---|---|
| [hello.am](hello.am) | A class, a property and `main` |
| [literals.am](literals.am) | Strings, heredocs, characters, numbers, symbols, arrays, hashes, ranges, tuples |
| [variables.am](variables.am) | Inference, annotations, scoping, `var` shadowing, constants |
| [numbers.am](numbers.am) | Numeric types, widening, narrowing, operators, precedence, compound assignment |
| [strings.am](strings.am) | .NET string methods and regular expressions |
| [control_flow.am](control_flow.am) | `if`, `unless`, ternary, `case`/`when`, loops, `break` and `next` |
| [nullability.am](nullability.am) | `T?`, nil checks and narrowing, `Bool?`, safe navigation |
| [null_safety_off.am](null_safety_off.am) | The `null_safety off` file directive |
| [methods.am](methods.am) | Returns, `Nil`/`Void`/`Never`, `?` and `!` methods, parameters, splats, aliases, generic methods |
| [blocks.am](blocks.am) | Blocks, `yield`, lambdas, `&` block passing, closures, non-local `return` |
| [dsl.am](dsl.am) | Receiver blocks (`with`) building a small HTML DSL |
| [classes.am](classes.am) | Construction, properties, access modifiers, class methods, custom `.new` |
| [inheritance.am](inheritance.am) | Abstract classes, `super`, and `self` and `super` as types |
| [generics.am](generics.am) | Generic classes, inference, constraints and `where` clauses |
| [protocols.am](protocols.am) | Protocols, default implementations, composition |
| [mixins.am](mixins.am) | Mixins with requirements and state, `include`, `extend`, `extend self` |
| [extensions.am](extensions.am) | Extension classes, including on `String`, `Array[T]` and the Kernel |
| [enums.am](enums.am) | Simple, flags and complex enums, enum methods, `.case` shorthand |
| [structs.am](structs.am) | Value types, generated constructors, copy semantics |
| [exceptions.am](exceptions.am) | `begin`/`rescue`/`else`/`ensure`, `retry`, inline `rescue`, custom exceptions |
| [destructuring.am](destructuring.am) | Multiple assignment, splats, discards, nesting, hash patterns, `deconstruct` |
| [collections.am](collections.am) | Arrays, hashes, ranges and the `Enumerable` methods |
| [interop.am](interop.am) | .NET namespaces, `use`, aliases, snake_case lookup, `out` and `ref` |
| [async.am](async.am) | `async`/`await` and async lambdas |
| [disposable.am](disposable.am) | `Disposable` and `use` |
| [attributes.am](attributes.am) | .NET and custom attributes, read back with reflection |
| [metaprogramming.am](metaprogramming.am) | `responds_to?`, `send`, `method_missing`, operator overloading |
| [structural_typing.am](structural_typing.am) | Untyped parameters on private methods |
| [namespaces.am](namespaces.am) | Namespaces, `::` references and `use` |
| [kernel.am](kernel.am) | `puts`, `print`, `p`, `pp`, `rand` and `sleep` |

[errors.am](errors.am) is deliberately broken, to show the compiler's diagnostics.
