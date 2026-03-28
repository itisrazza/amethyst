using System;

namespace Amethyst.Runtime;

/// <summary>
/// Errors-as-values type. Represents either a success value of type <typeparamref name="T"/>
/// or an error of type <typeparamref name="E"/>. Amethyst source uses this as
/// <c>Result[T, E]</c> with no special syntax beyond normal generic types.
/// </summary>
public readonly struct Result<T, E>
{
    private readonly T? _value;
    private readonly E? _error;

    private Result(T value) { _value = value; _error = default; IsOk = true; }
    private Result(E error) { _value = default; _error = error; IsOk = false; }

    public bool IsOk { get; }
    public bool IsError => !IsOk;

    public static Result<T, E> Ok(T value) => new(value);
    public static Result<T, E> Error(E error) => new(error);

    /// <summary>Returns the value, or throws <see cref="ResultUnwrapException"/> if this is an error.</summary>
    public T Unwrap()
    {
        if (!IsOk)
            throw new ResultUnwrapException($"Called Unwrap on an error Result: {_error}");
        return _value!;
    }

    /// <summary>Returns the value, or <paramref name="defaultValue"/> if this is an error.</summary>
    public T UnwrapOr(T defaultValue) => IsOk ? _value! : defaultValue;

    /// <summary>Returns the error, or throws if this is an ok result.</summary>
    public E UnwrapError()
    {
        if (IsOk)
            throw new ResultUnwrapException($"Called UnwrapError on an ok Result: {_value}");
        return _error!;
    }

    public override string ToString() => IsOk ? $"Ok({_value})" : $"Error({_error})";
}

public sealed class ResultUnwrapException : Exception
{
    public ResultUnwrapException(string message) : base(message) { }
}
