using RemoteX.Core.Errors;

namespace RemoteX.Core.Results;

/// <summary>
/// Represents the outcome of an operation without relying on exceptions for expected failures.
/// </summary>
public class OperationResult
{
    protected OperationResult(bool isSuccess, AppError? error)
    {
        IsSuccess = isSuccess;
        Error = error;
    }

    public bool IsSuccess { get; }
    public bool IsFailure => !IsSuccess;
    public AppError? Error { get; }

    public static OperationResult Success() => new(true, null);

    public static OperationResult Failure(ErrorCode code, string message, string? userMessage = null, bool isTransient = false)
        => new(false, new AppError(code, message, userMessage, isTransient));

    public static OperationResult Failure(AppError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new(false, error);
    }
}

/// <summary>
/// Represents the outcome of an operation returning a typed value on success.
/// </summary>
public sealed class OperationResult<T> : OperationResult
{
    private OperationResult(bool isSuccess, T? value, AppError? error)
        : base(isSuccess, error)
    {
        Value = value;
    }

    public T? Value { get; }

    public static OperationResult<T> Success(T value) => new(true, value, null);

    public new static OperationResult<T> Failure(ErrorCode code, string message, string? userMessage = null, bool isTransient = false)
        => new(false, default, new AppError(code, message, userMessage, isTransient));

    public new static OperationResult<T> Failure(AppError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new(false, default, error);
    }
}
