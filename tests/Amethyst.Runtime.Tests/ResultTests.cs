using Amethyst.Runtime;
using Xunit;

namespace Amethyst.Runtime.Tests;

public class ResultTests
{
    [Fact]
    public void Ok_IsOk_True()
    {
        var r = Result<int, string>.Ok(42);
        Assert.True(r.IsOk);
        Assert.False(r.IsError);
    }

    [Fact]
    public void Error_IsError_True()
    {
        var r = Result<int, string>.Error("oops");
        Assert.False(r.IsOk);
        Assert.True(r.IsError);
    }

    [Fact]
    public void Unwrap_OnOk_ReturnsValue()
    {
        var r = Result<int, string>.Ok(7);
        Assert.Equal(7, r.Unwrap());
    }

    [Fact]
    public void Unwrap_OnError_Throws()
    {
        var r = Result<int, string>.Error("bad");
        Assert.Throws<ResultUnwrapException>(() => r.Unwrap());
    }

    [Fact]
    public void UnwrapOr_OnOk_ReturnsValue()
    {
        var r = Result<int, string>.Ok(3);
        Assert.Equal(3, r.UnwrapOr(0));
    }

    [Fact]
    public void UnwrapOr_OnError_ReturnsDefault()
    {
        var r = Result<int, string>.Error("fail");
        Assert.Equal(0, r.UnwrapOr(0));
    }

    [Fact]
    public void UnwrapError_OnError_ReturnsError()
    {
        var r = Result<int, string>.Error("msg");
        Assert.Equal("msg", r.UnwrapError());
    }

    [Fact]
    public void UnwrapError_OnOk_Throws()
    {
        var r = Result<int, string>.Ok(1);
        Assert.Throws<ResultUnwrapException>(() => r.UnwrapError());
    }

    [Fact]
    public void ToString_Ok_IncludesValue()
    {
        var r = Result<int, string>.Ok(42);
        Assert.Contains("42", r.ToString());
    }

    [Fact]
    public void ToString_Error_IncludesError()
    {
        var r = Result<int, string>.Error("oops");
        Assert.Contains("oops", r.ToString());
    }
}
