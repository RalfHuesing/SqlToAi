using System.Diagnostics.CodeAnalysis;

namespace SqlToAi.Domain;

#pragma warning disable CA1000 // Do not declare static members on generic types

public sealed class Result
{
    private readonly SqlToAiError? _error;

    [MemberNotNullWhen(false, nameof(_error))]
    public bool IsSuccess { get; }

    [MemberNotNullWhen(true, nameof(_error))]
    public bool IsFailure => !IsSuccess;

    public SqlToAiError Error => IsFailure ? _error : throw new InvalidOperationException("Cannot access error of a successful result.");

    private Result(bool isSuccess, SqlToAiError? error)
    {
        IsSuccess = isSuccess;
        _error = error;
    }

    public static Result Success() => new(true, null);

    public static Result Failure(SqlToAiError error) => new(false, error);

    public static implicit operator Result(SqlToAiError error) => Failure(error);
}

public sealed class Result<T>
{
    private readonly T? _value;
    private readonly SqlToAiError? _error;

    [MemberNotNullWhen(true, nameof(_value))]
    [MemberNotNullWhen(false, nameof(_error))]
    public bool IsSuccess { get; }

    [MemberNotNullWhen(true, nameof(_error))]
    [MemberNotNullWhen(false, nameof(_value))]
    public bool IsFailure => !IsSuccess;

    public T Value => IsSuccess ? _value : throw new InvalidOperationException("Cannot access value of a failed result.");

    public SqlToAiError Error => IsFailure ? _error : throw new InvalidOperationException("Cannot access error of a successful result.");

    private Result(T value)
    {
        _value = value;
        _error = null;
        IsSuccess = true;
    }

    private Result(SqlToAiError error)
    {
        _value = default;
        _error = error;
        IsSuccess = false;
    }

    public static Result<T> Success(T value) => new(value);

    public static Result<T> Failure(SqlToAiError error) => new(error);

    public static implicit operator Result<T>(T value) => Success(value);

    public static implicit operator Result<T>(SqlToAiError error) => Failure(error);
}
