using Amethyst.Runtime;
using Xunit;

namespace Amethyst.Runtime.Tests;

public class SymbolTests
{
    [Fact]
    public void For_SameName_ReturnsSameInstance()
    {
        var a = Symbol.For("name");
        var b = Symbol.For("name");
        Assert.Same(a, b);
    }

    [Fact]
    public void For_DifferentNames_ReturnsDifferentInstances()
    {
        var a = Symbol.For("foo");
        var b = Symbol.For("bar");
        Assert.NotSame(a, b);
    }

    [Fact]
    public void Equality_SameName_IsEqual()
    {
        var a = Symbol.For("x");
        var b = Symbol.For("x");
        Assert.Equal(a, b);
        Assert.True(a == b);
    }

    [Fact]
    public void Equality_DifferentNames_IsNotEqual()
    {
        var a = Symbol.For("x");
        var b = Symbol.For("y");
        Assert.NotEqual(a, b);
        Assert.True(a != b);
    }

    [Fact]
    public void ToString_IncludesColon()
    {
        Assert.Equal(":hello", Symbol.For("hello").ToString());
    }

    [Fact]
    public void For_NullName_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => Symbol.For(null!));
    }

    [Fact]
    public void For_EmptyString_IsValid()
    {
        var s = Symbol.For("");
        Assert.NotNull(s);
        Assert.Equal(":", s.ToString());
    }

    [Fact]
    public void For_IsThreadSafe()
    {
        // Concurrently create symbols with the same name; all should be the same instance.
        var symbols = new Symbol[100];
        Parallel.For(0, 100, i => { symbols[i] = Symbol.For("concurrent"); });
        var first = symbols[0];
        Assert.All(symbols, s => Assert.Same(first, s));
    }
}
