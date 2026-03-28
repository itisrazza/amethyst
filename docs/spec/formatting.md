# Formatting (`am fmt`)

This document captures the canonical style rules that `am fmt` will enforce.
Rules marked `[TBD]` are open questions.

---

## Indentation

- **2 spaces** per level. No tabs.
- The body of every `def/end`, `class/end`, `if/end`, `do/end`, etc. is indented one level.

## Line length

- Soft limit: **100 characters**. `am fmt` wraps where it can; it never truncates tokens.
- `[TBD]` Hard limit / warning threshold.

## Blank lines

- **One** blank line between method definitions at the top level.
- **One** blank line between method definitions inside a class/struct/mixin.
- **No** blank line between a class header and its first member.
- **No** blank line between a `property`/`getter`/`setter` block and the first method that follows it.
- `[TBD]` Whether to allow a blank line after the opening `def` line for long methods.
- Strip trailing blank lines at the end of a block (before `end`).
- Exactly **one** trailing newline at end of file.

## Method definitions

- Zero-parameter methods: written **without parentheses** (`def foo: ReturnType`).
- Parameters: no space before `:` in positional params (`name: String`); space after `:`.
- Keyword parameters: `name:: String` — no space before `::`, space after.
- Return type annotation is **required** on public methods (enforced by AM3006); `am fmt` does not add it, but it does not remove it either.
- `[TBD]` Whether `am fmt` reformats the parameter list when it exceeds the line limit.

## Operators and spacing

- Binary operators: **one space** on each side (`x + y`, `a == b`, `x > 7`).
- Unary operators: **no space** between operator and operand (`-x`, `!flag`, `~mask`).
- Assignment: **one space** on each side of `=` and compound-assignment operators.
- No space before `:` in type annotations (`var x: Int`).
- No space inside `()`, `[]`, `{}` at the boundaries (`foo(a, b)` not `foo( a, b )`).
- One space after `,` in argument/parameter lists.

## String interpolation

- Prefer `"#{expr}"` over `"" + expr.to_s` for inline values.
- `[TBD]` Whether complex expressions inside `#{}` should be extracted to a local.

## Trailing whitespace

- No trailing whitespace on any line.

## `end` keywords

- `end` is always on its own line, aligned with the opening keyword.

## Comments

- `#` comment marker followed by **one space** (`# comment`, not `#comment`).
- Inline comments: at least **two spaces** before `#`. More is allowed for alignment.
- `[TBD]` Block-comment style (none defined yet in the language).

## Imports / `use`

- `[TBD]` — `use` declarations not yet in the language spec.

---

*Implementation is deferred. This document tracks intended style decisions so they can inform `am fmt` when the time comes.*
