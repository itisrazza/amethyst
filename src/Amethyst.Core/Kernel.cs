using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;
using Amethyst.Runtime;

namespace Amethyst;

/// <summary>
/// Methods available everywhere without a receiver: <c>puts</c>, <c>print</c>, <c>p</c>,
/// <c>pp</c>, <c>rand</c> and <c>sleep</c>. Also the conversions every value supports.
/// </summary>
[AmethystLibrary]
public static class Kernel
{
    private static readonly Random random = new();

    /// <summary>Prints an empty line.</summary>
    public static void Puts() => Console.Out.WriteLine();

    /// <summary>Prints a value followed by a newline.</summary>
    public static void Puts(object? value) => Console.Out.WriteLine(ToS(value));

    /// <summary>Prints a value without a newline.</summary>
    public static void Print(object? value) => Console.Out.Write(ToS(value));

    /// <summary>Prints an inspected value.</summary>
    public static void P(object? value) => Console.Out.WriteLine(Inspect(value));

    /// <summary>Pretty-prints an inspected value.</summary>
    public static void Pp(object? value) => Console.Out.WriteLine(Inspect(value));

    /// <summary>A random number from 0 up to, but not including, <paramref name="max"/>.</summary>
    public static int Rand(int max) => random.Next(max);

    /// <summary>A random number from 0.0 up to, but not including, 1.0.</summary>
    public static double Rand() => random.NextDouble();

    /// <summary>Pauses for the given number of seconds.</summary>
    public static void Sleep(double seconds) => Thread.Sleep(TimeSpan.FromSeconds(seconds));

    /// <summary>The string form of a value, as <c>puts</c> and interpolation show it.</summary>
    public static string ToS(object? value) => value switch
    {
        null => "",
        string s => s,
        bool b => b ? "True" : "False",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    /// <summary>A developer-facing representation: strings quoted, nil shown.</summary>
    public static string Inspect(object? value)
    {
        switch (value)
        {
            case null: return "nil";
            case string s: return Quote(s);
            case char c: return "'" + c + "'";
            case IDictionary dict:
            {
                var parts = new List<string>();
                foreach (DictionaryEntry e in dict) parts.Add(Inspect(e.Key) + " => " + Inspect(e.Value));
                return "{" + string.Join(", ", parts) + "}";
            }
            case IEnumerable list when value is not Amethyst.Runtime.Range:
            {
                var parts = new List<string>();
                foreach (var item in list) parts.Add(Inspect(item));
                return "[" + string.Join(", ", parts) + "]";
            }
            default: return ToS(value);
        }
    }

    private static string Quote(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in s)
        {
            sb.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\t' => "\\t",
                '\r' => "\\r",
                _ => c.ToString(),
            });
        }
        return sb.Append('"').ToString();
    }

    /// <summary>Concatenates the string forms of the parts of an interpolated string.</summary>
    public static string Interpolate(object?[] parts)
    {
        var sb = new StringBuilder();
        foreach (var p in parts) sb.Append(ToS(p));
        return sb.ToString();
    }

    /// <summary>Ruby's <c>===</c>, used by <c>case</c>/<c>when</c> when the subject is <c>Any</c>.</summary>
    public static bool CaseEquals(object? pattern, object? value) => pattern switch
    {
        Amethyst.Runtime.Range r => value is int i && r.Includes(i),
        Type t => t.IsInstanceOfType(value),
        _ => Equals(pattern, value) || (IsNumber(pattern) && IsNumber(value) &&
                                         Convert.ToDouble(pattern) == Convert.ToDouble(value) &&
                                         pattern!.GetType() == value!.GetType()),
    };

    private static bool IsNumber(object? o) => o is int or long or double or float or decimal or byte;
}

/// <summary>Members every object responds to.</summary>
[AmethystLibrary]
public static class ObjectExtensions
{
    /// <summary>The string form of the value.</summary>
    [AmethystName("to_s")]
    public static string ToS(this object? value) => Kernel.ToS(value);

    /// <summary>The developer-facing representation of the value.</summary>
    [AmethystName("inspect")]
    public static string Inspect(this object? value) => Kernel.Inspect(value);

    /// <summary>Whether the object has a public method or property with this Amethyst name.</summary>
    [AmethystName("responds_to?")]
    public static bool RespondsTo(this object value, Symbol name) =>
        Dynamic.FindMember(value.GetType(), name.Name) != null;

    /// <summary>Calls the method or property with this Amethyst name.</summary>
    [AmethystName("send")]
    public static object? Send(this object value, Symbol name, params object?[] args) =>
        Dynamic.Invoke(value, name.Name, args);
}

/// <summary>Reflection-based message dispatch for <c>send</c> and <c>responds_to?</c>.</summary>
public static class Dynamic
{
    /// <summary>The .NET names an Amethyst member name may compile to.</summary>
    public static IEnumerable<string> CandidateNames(string name)
    {
        yield return name;
        var bare = name.TrimEnd('?', '!');
        var pascal = string.Concat(bare.Split('_', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
        if (name.EndsWith('?'))
        {
            yield return "Is" + pascal;
            yield return pascal;
            yield return pascal + "OrDefault";
            yield return pascal + "Question";
        }
        else yield return pascal;
    }

    public static MemberInfo? FindMember(Type type, string name)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
        foreach (var m in type.GetMembers(flags))
        {
            if (m.GetCustomAttribute<AmethystNameAttribute>()?.OriginalName == name) return m;
        }
        foreach (var candidate in CandidateNames(name))
        {
            var members = type.GetMember(candidate, MemberTypes.Method | MemberTypes.Property, flags);
            if (members.Length > 0) return members[0];
        }
        return null;
    }

    public static object? Invoke(object target, string name, object?[] args)
    {
        var member = FindMember(target.GetType(), name)
            ?? throw new MissingMethodException(target.GetType().Name, name);
        return member switch
        {
            PropertyInfo p => p.GetValue(target),
            MethodInfo m => m.Invoke(target, args),
            _ => throw new MissingMethodException(target.GetType().Name, name),
        };
    }
}
