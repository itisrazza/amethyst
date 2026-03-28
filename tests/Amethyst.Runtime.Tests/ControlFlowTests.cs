using Amethyst.Runtime;
using Xunit;

namespace Amethyst.Runtime.Tests;

public class ControlFlowTests
{
    [Fact]
    public void ControlFlowReturnException_StoresTargetIdAndValue()
    {
        var ex = new ControlFlowReturnException(42, "hello");
        Assert.Equal(42, ex.TargetId);
        Assert.Equal("hello", ex.Value);
    }

    [Fact]
    public void ControlFlowReturnException_NullValue_IsAllowed()
    {
        var ex = new ControlFlowReturnException(1);
        Assert.Equal(1, ex.TargetId);
        Assert.Null(ex.Value);
    }

    [Fact]
    public void ControlFlowBreakException_StoresTargetIdAndValue()
    {
        var ex = new ControlFlowBreakException(7, 99);
        Assert.Equal(7, ex.TargetId);
        Assert.Equal(99, ex.Value);
    }

    [Fact]
    public void ControlFlowReturnException_DifferentTargetIds_AreDistinguishable()
    {
        // Simulates catching only your own TargetId (compiler pattern).
        const int myTargetId = 5;
        var thrown = new ControlFlowReturnException(99, "not mine");

        bool caught = false;
        try
        {
            throw thrown;
        }
        catch (ControlFlowReturnException e) when (e.TargetId == myTargetId)
        {
            caught = true;
        }
        catch (ControlFlowReturnException)
        {
            // Different target — re-throw in real code; just ignore here.
        }

        Assert.False(caught);
    }

    [Fact]
    public void ControlFlowReturnException_MatchingTargetId_IsCaught()
    {
        const int myTargetId = 5;
        var thrown = new ControlFlowReturnException(myTargetId, "mine");

        object? capturedValue = null;
        try
        {
            throw thrown;
        }
        catch (ControlFlowReturnException e) when (e.TargetId == myTargetId)
        {
            capturedValue = e.Value;
        }

        Assert.Equal("mine", capturedValue);
    }
}
