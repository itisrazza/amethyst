using System.Text.RegularExpressions;
using Amethyst.Runtime;

namespace Amethyst;

/// <summary>Regex helpers on strings and regular expressions.</summary>
[AmethystLibrary]
public static class RegexExtensions
{
    [AmethystName("matches?")]
    public static bool IsMatches(this Regex regex, string input) => regex.IsMatch(input);

    [AmethystName("match"), AmethystPreferred]
    public static Match? MatchOrNil(this Regex regex, string input)
    {
        var m = regex.Match(input);
        return m.Success ? m : null;
    }

    [AmethystName("match")]
    public static Match? MatchOrNil(this string input, Regex regex) => regex.MatchOrNil(input);

    [AmethystName("match_all")]
    public static List<Match> MatchAll(this string input, Regex regex) => regex.Matches(input).ToList();

    [AmethystName("gsub")]
    public static string Gsub(this string input, Regex regex, Func<string, string> block) =>
        regex.Replace(input, m => block(m.Value));

    [AmethystName("gsub")]
    public static string Gsub(this string input, Regex regex, string replacement) =>
        regex.Replace(input, replacement);

    [AmethystName("sub")]
    public static string Sub(this string input, Regex regex, string replacement) =>
        regex.Replace(input, replacement, 1);

    [AmethystName("sub")]
    public static string Sub(this string input, Regex regex, Func<string, string> block) =>
        regex.Replace(input, m => block(m.Value), 1);

    [AmethystName("split")]
    public static List<string> Split(this string input, Regex regex) => regex.Split(input).ToList();

    [AmethystName("[]")]
    public static string? Group(this Match match, int index) =>
        match.Groups[index].Success ? match.Groups[index].Value : null;

    [AmethystName("[]")]
    public static string? Group(this Match match, Symbol name) =>
        match.Groups[name.Name].Success ? match.Groups[name.Name].Value : null;

    [AmethystName("start")]
    public static int Start(this Match match) => match.Index;

    [AmethystName("end")]
    public static int End(this Match match) => match.Index + match.Length;
}

/// <summary>Numeric conversions: <c>to_int</c>, <c>to_long</c>, <c>to_float</c>, <c>to_byte</c>.</summary>
[AmethystLibrary]
public static class NumericExtensions
{
    [AmethystName("to_int")] public static int ToInt(this double v) => (int)v;
    [AmethystName("to_int")] public static int ToInt(this float v) => (int)v;
    [AmethystName("to_int")] public static int ToInt(this long v) => unchecked((int)v);
    [AmethystName("to_int")] public static int ToInt(this decimal v) => (int)v;
    [AmethystName("to_int")] public static int ToInt(this int v) => v;
    [AmethystName("to_int")] public static int ToInt(this string v) => int.Parse(v);
    [AmethystName("to_long")] public static long ToLong(this double v) => (long)v;
    [AmethystName("to_long")] public static long ToLong(this int v) => v;
    [AmethystName("to_long")] public static long ToLong(this long v) => v;
    [AmethystName("to_float")] public static double ToFloat(this int v) => v;
    [AmethystName("to_float")] public static double ToFloat(this long v) => v;
    [AmethystName("to_float")] public static double ToFloat(this double v) => v;
    [AmethystName("to_float")] public static double ToFloat(this float v) => v;
    [AmethystName("to_float")] public static double ToFloat(this decimal v) => (double)v;
    [AmethystName("to_float")] public static double ToFloat(this string v) =>
        double.Parse(v, System.Globalization.CultureInfo.InvariantCulture);
    [AmethystName("to_byte")] public static byte ToByte(this int v) => unchecked((byte)v);
    [AmethystName("to_byte")] public static byte ToByte(this long v) => unchecked((byte)v);
    [AmethystName("to_byte")] public static byte ToByte(this double v) => unchecked((byte)v);
    [AmethystName("to_i")] public static int ToI(this string v) => int.Parse(v);
    [AmethystName("to_f")] public static double ToF(this string v) =>
        double.Parse(v, System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>Helpers on enums and disposables.</summary>
[AmethystLibrary]
public static class MiscExtensions
{
    /// <summary>Whether a flags value includes <paramref name="flag"/>.</summary>
    [AmethystName("includes?")]
    public static bool Includes<T>(this T value, T flag) where T : struct, Enum => value.HasFlag(flag);

    /// <summary>Passes the object to the block and disposes of it however the block exits.</summary>
    [AmethystName("use")]
    public static void Use<T>(this T resource, Action<T> block) where T : IDisposable
    {
        try { block(resource); }
        finally { resource.Dispose(); }
    }

    /// <summary>Passes the object to the block, returns the block's value, and disposes of the object.</summary>
    [AmethystName("use")]
    public static R Use<T, R>(this T resource, Func<T, R> block) where T : IDisposable
    {
        try { return block(resource); }
        finally { resource.Dispose(); }
    }

    /// <summary>The symbol's name without the colon.</summary>
    [AmethystName("to_sym")]
    public static Symbol ToSym(this string s) => Symbol.For(s);
}
