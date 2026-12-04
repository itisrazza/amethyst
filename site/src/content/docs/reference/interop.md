---
title: ".NET Interop"
sidebar:
  order: 11
---

Amethyst compiles to .NET IL and interoperates bidirectionally with C# and other
.NET languages.

## Namespaces and Imports

All .NET namespaces are available by their full name without any import:

```amethyst
list = System::Collections::Generic::List[String].new
```

### `use` — bring names into scope

```amethyst
use System::Collections::Generic

list = List[String].new
dict = Dictionary[String, Int].new
```

### Aliasing

Assigning a namespace or type to a `PascalCase` name declares an alias. Aliases are
resolved at compile time and are not constants or values:

```amethyst
Json  = System::Text::Json
Names = Array[String]

serializer = Json::JsonSerializer.new
names      = Names.new
```

---

## Calling C# from Amethyst

C# classes, methods, and generics are usable directly. The interop API is intentionally
explicit — no hidden rewrites or magic, so code is understandable without IDE tooling.

### Method and Property Casing

.NET follows consistent `PascalCase` conventions, so Amethyst transparently maps
between `snake_case` and `PascalCase` in both directions.

**Calling existing assemblies** — lookup order when resolving a name:

1. Exact match (e.g. `add` → looks for `add`)
2. `snake_case` → `PascalCase` conversion (e.g. `add` → looks for `Add`)
3. Name as-is (fallback)

If a collision exists (both `add` and `Add` are defined), the exact-cased variant wins:

```amethyst
list.add("hello")        # resolves to List.Add — transparent
list.Add("hello")        # resolves to List.Add — exact match
```

**Amethyst output** — methods and properties are mangled to `PascalCase` in the
compiled IL. The compiler automatically adds `@[AmethystName("original_name")]` to
preserve the original name for Amethyst consumers:

```amethyst
def save_user(user: User): Void   # compiles as SaveUser() in IL
                                  # @[AmethystName("save_user")] added automatically
```

C# sees `SaveUser()`. Amethyst code calling the same assembly resolves `save_user`
back to `SaveUser` via the `@[AmethystName]` attribute.

:::tip[Like a duck]
Amethyst is `snake_case` on the surface and `PascalCase` underneath. Like a duck: calm above the water, paddling furiously below.
:::

### Generics

C# generic types use Amethyst's `[T]` bracket syntax:

```amethyst
list = List[String].new
dict = Dictionary[String, Int].new
```

### `out` Parameters

Pass `out variable` at the call site. The variable comes into scope after the call
with its type inferred from the C# signature:

```amethyst
success = Int32.try_parse("42", out result)
# result: Int is now in scope
```

### `ref` Parameters

Pass `ref variable` at the call site:

```amethyst
swap(ref a, ref b)
```

Amethyst's own method signatures do not use `out` or `ref` — these keywords appear
only when calling C# methods that declare them.

---

## Exposing Amethyst to C#

Amethyst types compile to standard .NET types and are fully visible to C#:

| Amethyst | C# sees |
|---|---|
| `class Foo` | `public class Foo` |
| `property name: String` | `public string Name { get; set; }` |
| `getter name: String` | `public string Name { get; }` |
| `def valid?` | `public bool IsValid()` |
| `def save!` | `public void Save()` |
| `@[Serializable]` | `[Serializable]` |
| `namespace MyApp` | `namespace MyApp` |

---

## Async / Await

Amethyst supports `async`/`await` as first-class keywords, mapping directly to .NET's
`Task<T>` model.

```amethyst
async def fetch(url: String): String
  response = await http.get(url)
  await response.read_body
end
```

The return type annotation is written as the unwrapped type. The compiler wraps it in
`Task<T>` in the compiled IL:

| Amethyst signature | Compiled IL |
|---|---|
| `async def foo(): String` | `async Task<string> Foo()` |
| `async def foo(): Void` | `async Task Foo()` |

### Rules

- `await` is only valid inside an `async` method — a compile error otherwise
- Calling a C# `Task<T>` method without `await` returns the `Task[T]` object
- `await` unwraps any `Task[T]` or `Task` — including those returned from C# methods

```amethyst
# Calling a C# async method
async def load_data(): Array[User]
  task = http.GetAsync(url)      # Task[Response] — not yet awaited
  response = await task          # unwrap
  await response.Content.ReadAsStringAsync
end
```

### Async Lambdas

```amethyst
fetcher = async ->(url: String): String { await http.get(url) }
```

---

## Null Safety at Interop Boundaries

When calling C# code that predates nullable reference type annotations, use
`null_safety off` at the top of the interop file:

```amethyst
null_safety off

namespace MyApp::LegacyInterop
```

See [Types](types.md) for details.
