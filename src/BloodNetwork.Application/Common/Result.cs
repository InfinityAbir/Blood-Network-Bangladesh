namespace BloodNetwork.Application.Common;

public class Result<T>
{
    public bool IsSuccess { get; private set; }
    public T? Value { get; private set; }
    public string? Error { get; private set; }
    public bool IsNotFound { get; private set; }
    /// <summary>Machine-readable reason a client can branch on (e.g. "email_not_verified").</summary>
    public string? ErrorCode { get; private set; }
    /// <summary>Extra non-sensitive data for the client alongside <see cref="ErrorCode"/>.</summary>
    public object? ErrorData { get; private set; }

    public static Result<T> Success(T value) => new() { IsSuccess = true, Value = value };
    public static Result<T> Failure(string error) => new() { IsSuccess = false, Error = error };
    public static Result<T> Failure(string error, string errorCode, object? errorData = null) =>
        new() { IsSuccess = false, Error = error, ErrorCode = errorCode, ErrorData = errorData };
    public static Result<T> NotFound() => new() { IsSuccess = false, IsNotFound = true };
}
