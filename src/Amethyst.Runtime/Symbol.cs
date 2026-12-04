using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Amethyst.Runtime;

/// <summary>
/// Lightweight interned identifier. Amethyst :symbols compile to this type.
/// Symbols with the same name are always the same instance (interned).
/// </summary>
public sealed class Symbol : IEquatable<Symbol>
{
    private static readonly ConcurrentDictionary<string, Symbol> _intern = new(StringComparer.Ordinal);

    private Symbol(string name) => Name = name;

    public string Name { get; }

    /// <summary>Returns the canonical Symbol for the given name, creating it if needed.</summary>
    public static Symbol For(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _intern.GetOrAdd(name, static n => new Symbol(n));
    }

    /// <summary>The symbol for a name, or null for null (attribute classes store symbols as names).</summary>
    public static Symbol? FromName(string? name) => name is null ? null : For(name);

    /// <summary>The name of a symbol, or null for null.</summary>
    public static string? NameOf(Symbol? symbol) => symbol?.Name;

    public bool Equals(Symbol? other) => ReferenceEquals(this, other);
    public override bool Equals(object? obj) => obj is Symbol s && Equals(s);
    public override int GetHashCode() => RuntimeHelpers.GetHashCode(this);
    public override string ToString() => $":{Name}";

    public static bool operator ==(Symbol? left, Symbol? right) => ReferenceEquals(left, right);
    public static bool operator !=(Symbol? left, Symbol? right) => !ReferenceEquals(left, right);
}
