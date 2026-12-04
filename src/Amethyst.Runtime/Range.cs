using System.Collections;

namespace Amethyst.Runtime;

/// <summary>
/// An Amethyst integer range: <c>1..10</c> (inclusive) or <c>1...10</c> (exclusive).
/// A value type; enumerable from <see cref="Start"/> towards <see cref="End"/>.
/// </summary>
[AmethystName("Range")]
public readonly struct Range : IEnumerable<int>, IEquatable<Range>
{
    public Range(int start, int end, bool exclusive)
    {
        Start = start;
        End = end;
        IsExclusive = exclusive;
    }

    /// <summary>The first value.</summary>
    public int Start { get; }

    /// <summary>The last value, or one past it when <see cref="IsExclusive"/>.</summary>
    public int End { get; }

    /// <summary>True for <c>a...b</c>, which leaves out <see cref="End"/>.</summary>
    public bool IsExclusive { get; }

    /// <summary>The last value the range includes.</summary>
    public int Last => IsExclusive ? End - 1 : End;

    /// <summary>The number of values in the range.</summary>
    public int Count => Math.Max(0, Last - Start + 1);

    /// <summary>Whether <paramref name="value"/> lies within the range.</summary>
    [AmethystName("includes?")]
    public bool Includes(int value) => value >= Start && value <= Last;

    /// <summary>The values of the range as an array.</summary>
    [AmethystName("to_array")]
    public List<int> ToArray()
    {
        var list = new List<int>(Count);
        for (var i = Start; i <= Last; i++) list.Add(i);
        return list;
    }

    public IEnumerator<int> GetEnumerator()
    {
        for (var i = Start; i <= Last; i++) yield return i;
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public bool Equals(Range other) =>
        Start == other.Start && End == other.End && IsExclusive == other.IsExclusive;

    public override bool Equals(object? obj) => obj is Range r && Equals(r);
    public override int GetHashCode() => HashCode.Combine(Start, End, IsExclusive);
    public override string ToString() => $"{Start}{(IsExclusive ? "..." : "..")}{End}";

    /// <summary>Converts to a <see cref="System.Range"/> for slicing.</summary>
    public System.Range ToSystemRange() => new(Start, IsExclusive ? End : End + 1);
}

/// <summary>
/// The default exception raised by <c>raise "message"</c>.
/// </summary>
public class RuntimeException : Exception
{
    public RuntimeException() { }
    public RuntimeException(string message) : base(message) { }
    public RuntimeException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Marks a library method that takes precedence over an instance member of the same
/// Amethyst name (for example <c>Regex#match</c>, which returns <c>Match?</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class AmethystPreferredAttribute : Attribute { }

/// <summary>
/// Marks a class whose public static methods are available everywhere without a receiver
/// (the Kernel), or a static class of extension methods the compiler should search.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class AmethystLibraryAttribute : Attribute { }
