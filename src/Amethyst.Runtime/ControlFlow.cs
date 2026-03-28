namespace Amethyst.Runtime;

/// <summary>
/// Thrown by a non-local <c>return</c> inside a block to exit the method that yielded the block.
/// Each method that uses <c>yield</c> is assigned a unique <see cref="TargetId"/> at compile time.
/// The <c>yield</c> site wraps the block invocation in a try/catch and intercepts only the
/// exception whose <see cref="TargetId"/> matches — enabling correct behaviour in nested yields.
/// </summary>
public sealed class ControlFlowReturnException : Exception
{
    public ControlFlowReturnException(int targetId, object? value = null)
        : base("Non-local return from block")
    {
        TargetId = targetId;
        Value = value;
    }

    /// <summary>Compiler-assigned ID for the method that owns the yield site.</summary>
    public int TargetId { get; }

    /// <summary>The value being returned (may be null for Void returns).</summary>
    public object? Value { get; }
}

/// <summary>
/// Thrown by a <c>break</c> inside a block to exit the method that yielded the block.
/// </summary>
public sealed class ControlFlowBreakException : Exception
{
    public ControlFlowBreakException(int targetId, object? value = null)
        : base("Non-local break from block")
    {
        TargetId = targetId;
        Value = value;
    }

    public int TargetId { get; }
    public object? Value { get; }
}
