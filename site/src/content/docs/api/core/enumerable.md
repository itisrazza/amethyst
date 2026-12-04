---
title: Enumerable[T]
description: Collection operations for anything that can iterate.
sidebar:
  order: 1
  badge: { text: Proposed, variant: caution }
---

:::caution[Proposed API]
`Amethyst.Core` is not implemented yet. The method names come from the
[standard library specification](../../reference/standard-library.md#enumerablet-mixin);
the signatures are drafts.
:::

```amethyst
mixin Amethyst::Core::Enumerable[T]
  requires def each(&block: (T) -> Void): Void
end
```

`Enumerable[T]` gives any type that can iterate its elements the full set of collection
operations below.

- **Amethyst types** include it explicitly and implement `each`:

  ```amethyst
  class NumberList
    include Enumerable[Int]

    def each(&block: (Int) -> Void): Void
      @numbers.each(&block)
    end
  end
  ```

- **.NET types** that implement `IEnumerable<T>` get it automatically. `List[String]`,
  `HashSet[Int]` and any C# collection support `map`, `select` and the rest with no
  wrapping:

  ```amethyst
  names = List[String].new
  names.add("ada")
  names.add("grace")
  puts names.map { |name| name.to_upper }.first
  ```

## Iterating

| Signature | Description |
|---|---|
| `each_with_index(&block: (T, Int) -> Void): Void` | Yields each element with its zero-based index. |
| `each_slice(size: Int, &block: (Array[T]) -> Void): Void` | Yields consecutive, non-overlapping groups of `size` elements; the last may be shorter. |
| `each_cons(size: Int, &block: (Array[T]) -> Void): Void` | Yields every run of `size` consecutive elements (a sliding window). |

## Transforming

| Signature | Description |
|---|---|
| `map[R](&block: (T) -> R): Array[R]` | The result of the block for each element. |
| `flat_map[R](&block: (T) -> Array[R]): Array[R]` | Like `map`, then flattens one level. |
| `reduce[A](initial: A, &block: (A, T) -> A): A` | Folds the elements into an accumulator, starting from `initial`. |
| `group_by[K](&block: (T) -> K): Hash[K, Array[T]]` | Groups elements by the block's result. |
| `zip[U](other: Enumerable[U]): Array[Tuple[T, U]]` | Pairs elements by position; stops at the shorter sequence. |

## Filtering

| Signature | Description |
|---|---|
| `select(&block: (T) -> Bool): Array[T]` | Elements for which the block returns `true`. |
| `reject(&block: (T) -> Bool): Array[T]` | Elements for which the block returns `false`. |
| `take(count: Int): Array[T]` | The first `count` elements. |
| `drop(count: Int): Array[T]` | Everything after the first `count` elements. |

## Querying

| Signature | Description |
|---|---|
| `any?(&block: (T) -> Bool): Bool` | `true` if the block is `true` for at least one element. |
| `all?(&block: (T) -> Bool): Bool` | `true` if the block is `true` for every element (and for an empty collection). |
| `none?(&block: (T) -> Bool): Bool` | `true` if the block is `true` for no element. |
| `count: Int` | The number of elements. |
| `first: T?` | The first element, or `nil` if empty. |
| `last: T?` | The last element, or `nil` if empty. |

## Ordering

These require elements, or the block's result, to be
[`Comparable`](../../reference/modules.md#protocols).

| Signature | Description |
|---|---|
| `min: T?` | The smallest element, or `nil` if empty. |
| `max: T?` | The largest element, or `nil` if empty. |
| `min_by[K](&block: (T) -> K): T?` | The element with the smallest block result. |
| `max_by[K](&block: (T) -> K): T?` | The element with the largest block result. |
| `sort: Array[T]` | The elements in ascending order. |
| `sort_by[K](&block: (T) -> K): Array[T]` | The elements ordered by the block's result. |

## Converting

| Signature | Description |
|---|---|
| `to_array: Array[T]` | The elements as a new array. |
| `to_hash[K, V]: Hash[K, V]` | For an enumerable of `Tuple[K, V]` pairs, a hash of those pairs. |
