using Amethyst.Runtime;

namespace Amethyst;

/// <summary>
/// The <c>Enumerable</c> methods, available on every .NET <c>IEnumerable[T]</c>
/// (arrays, hashes, ranges, strings and any other collection).
/// </summary>
[AmethystLibrary]
public static class EnumerableExtensions
{
    [AmethystName("each")]
    public static void Each<T>(this IEnumerable<T> source, Action<T> block)
    {
        foreach (var item in source) block(item);
    }

    [AmethystName("each_with_index")]
    public static void EachWithIndex<T>(this IEnumerable<T> source, Action<T, int> block)
    {
        var i = 0;
        foreach (var item in source) block(item, i++);
    }

    [AmethystName("map")]
    public static List<R> Map<T, R>(this IEnumerable<T> source, Func<T, R> block) =>
        source.Select(block).ToList();

    [AmethystName("flat_map")]
    public static List<R> FlatMap<T, R>(this IEnumerable<T> source, Func<T, IEnumerable<R>> block) =>
        source.SelectMany(block).ToList();

    [AmethystName("select")]
    public static List<T> Filter<T>(this IEnumerable<T> source, Func<T, bool> block) =>
        source.Where(block).ToList();

    [AmethystName("reject")]
    public static List<T> Reject<T>(this IEnumerable<T> source, Func<T, bool> block) =>
        source.Where(x => !block(x)).ToList();

    [AmethystName("reduce")]
    public static A Reduce<T, A>(this IEnumerable<T> source, A initial, Func<A, T, A> block) =>
        source.Aggregate(initial, block);

    [AmethystName("reduce")]
    public static T Reduce<T>(this IEnumerable<T> source, Func<T, T, T> block) =>
        source.Aggregate(block);

    [AmethystName("any?")]
    public static bool IsAny<T>(this IEnumerable<T> source) => source.Any();

    [AmethystName("any?")]
    public static bool IsAny<T>(this IEnumerable<T> source, Func<T, bool> block) => source.Any(block);

    [AmethystName("all?")]
    public static bool IsAll<T>(this IEnumerable<T> source, Func<T, bool> block) => source.All(block);

    [AmethystName("none?")]
    public static bool IsNone<T>(this IEnumerable<T> source, Func<T, bool> block) => !source.Any(block);

    [AmethystName("empty?")]
    public static bool IsEmpty<T>(this IEnumerable<T> source) => !source.Any();

    [AmethystName("includes?")]
    public static bool Includes<T>(this IEnumerable<T> source, T item) => source.Contains(item);

    [AmethystName("count")]
    public static int Count<T>(this IEnumerable<T> source) => source.Count();

    [AmethystName("count")]
    public static int Count<T>(this IEnumerable<T> source, Func<T, bool> block) => source.Count(block);

    [AmethystName("first")]
    public static T? First<T>(this IEnumerable<T> source) => source.FirstOrDefault();

    [AmethystName("last")]
    public static T? Last<T>(this IEnumerable<T> source) => source.LastOrDefault();

    [AmethystName("min")]
    public static T? Min<T>(this IEnumerable<T> source) =>
        source.Any() ? Enumerable.Min(source) : default;

    [AmethystName("max")]
    public static T? Max<T>(this IEnumerable<T> source) =>
        source.Any() ? Enumerable.Max(source) : default;

    [AmethystName("min_by")]
    public static T? MinBy<T, K>(this IEnumerable<T> source, Func<T, K> block) =>
        Enumerable.MinBy(source, block);

    [AmethystName("max_by")]
    public static T? MaxBy<T, K>(this IEnumerable<T> source, Func<T, K> block) =>
        Enumerable.MaxBy(source, block);

    [AmethystName("sort"), AmethystPreferred]
    public static List<T> Sort<T>(this IEnumerable<T> source) => source.Order().ToList();

    [AmethystName("sort_by")]
    public static List<T> SortBy<T, K>(this IEnumerable<T> source, Func<T, K> block) =>
        source.OrderBy(block).ToList();

    [AmethystName("reverse"), AmethystPreferred]
    public static List<T> Reverse<T>(this IEnumerable<T> source) => Enumerable.Reverse(source).ToList();

    [AmethystName("group_by")]
    public static Dictionary<K, List<T>> GroupBy<T, K>(this IEnumerable<T> source, Func<T, K> block)
        where K : notnull
    {
        var result = new Dictionary<K, List<T>>();
        foreach (var item in source)
        {
            var key = block(item);
            if (!result.TryGetValue(key, out var list)) result[key] = list = new List<T>();
            list.Add(item);
        }
        return result;
    }

    [AmethystName("zip")]
    public static List<(T, U)> Zip<T, U>(this IEnumerable<T> source, IEnumerable<U> other) =>
        Enumerable.Zip(source, other).ToList();

    [AmethystName("take")]
    public static List<T> Take<T>(this IEnumerable<T> source, int count) => Enumerable.Take(source, count).ToList();

    [AmethystName("drop")]
    public static List<T> Drop<T>(this IEnumerable<T> source, int count) => source.Skip(count).ToList();

    [AmethystName("each_slice")]
    public static void EachSlice<T>(this IEnumerable<T> source, int size, Action<List<T>> block)
    {
        foreach (var chunk in source.Chunk(size)) block(chunk.ToList());
    }

    [AmethystName("each_cons")]
    public static void EachCons<T>(this IEnumerable<T> source, int size, Action<List<T>> block)
    {
        var items = source.ToList();
        for (var i = 0; i + size <= items.Count; i++) block(items.GetRange(i, size));
    }

    [AmethystName("to_array")]
    public static List<T> ToArray<T>(this IEnumerable<T> source) => source.ToList();

    [AmethystName("to_hash")]
    public static Dictionary<K, V> ToHash<K, V>(this IEnumerable<(K, V)> source) where K : notnull =>
        source.ToDictionary(p => p.Item1, p => p.Item2);

    [AmethystName("sum")]
    public static int Sum(this IEnumerable<int> source) => Enumerable.Sum(source);

    [AmethystName("sum")]
    public static double Sum(this IEnumerable<double> source) => Enumerable.Sum(source);

    [AmethystName("join")]
    public static string Join<T>(this IEnumerable<T> source, string separator) =>
        string.Join(separator, source.Select(x => Kernel.ToS(x)));
}

/// <summary>
/// Value-type versions of the <c>Enumerable</c> methods that return <c>T?</c>, so an empty
/// collection gives <c>nil</c> rather than zero.
/// </summary>
[AmethystLibrary]
public static class EnumerableValueExtensions
{
    [AmethystName("first")]
    public static T? First<T>(this IEnumerable<T> source) where T : struct
    {
        foreach (var item in source) return item;
        return null;
    }

    [AmethystName("last")]
    public static T? Last<T>(this IEnumerable<T> source) where T : struct
    {
        T? last = null;
        foreach (var item in source) last = item;
        return last;
    }

    [AmethystName("min")]
    public static T? Min<T>(this IEnumerable<T> source) where T : struct =>
        source.Any() ? Enumerable.Min(source) : null;

    [AmethystName("max")]
    public static T? Max<T>(this IEnumerable<T> source) where T : struct =>
        source.Any() ? Enumerable.Max(source) : null;

    [AmethystName("min_by")]
    public static T? MinBy<T, K>(this IEnumerable<T> source, Func<T, K> block) where T : struct =>
        source.Any() ? Enumerable.MinBy(source, block) : null;

    [AmethystName("max_by")]
    public static T? MaxBy<T, K>(this IEnumerable<T> source, Func<T, K> block) where T : struct =>
        source.Any() ? Enumerable.MaxBy(source, block) : null;
}

/// <summary>Subscripts with ranges and end-relative indices.</summary>
[AmethystLibrary]
public static class IndexingExtensions
{
    [AmethystName("[]")]
    public static T At<T>(this IList<T> list, Index index) => list[index.GetOffset(list.Count)];

    [AmethystName("[]")]
    public static List<T> Slice<T>(this List<T> list, Amethyst.Runtime.Range range) =>
        list.GetRange(range.Start, range.Count);

    [AmethystName("[]")]
    public static List<T> Slice<T>(this List<T> list, System.Range range)
    {
        var (offset, length) = range.GetOffsetAndLength(list.Count);
        return list.GetRange(offset, length);
    }

    [AmethystName("[]")]
    public static char At(this string s, Index index) => s[index];

    [AmethystName("[]")]
    public static string Slice(this string s, Amethyst.Runtime.Range range) => s.Substring(range.Start, range.Count);

    [AmethystName("[]")]
    public static string Slice(this string s, System.Range range) => s[range];

    /// <summary>The value for a key, or <c>default</c> when it is missing.</summary>
    [AmethystName("fetch")]
    public static V? Fetch<K, V>(this Dictionary<K, V> hash, K key) where K : notnull =>
        hash.TryGetValue(key, out var v) ? v : default;
}
