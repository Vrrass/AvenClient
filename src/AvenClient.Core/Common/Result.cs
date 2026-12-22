namespace AvenClient.Core.Common;

public enum ErrorSeverity
{
    Info,
    Warning,
    Error,
    Critical
}

public sealed class LauncherError
{
    public string Code { get; }
    public string Message { get; }
    public ErrorSeverity Severity { get; }
    public Exception? Exception { get; }
    public bool IsRetryable { get; }

    private LauncherError(string code, string message, ErrorSeverity severity, Exception? exception, bool isRetryable)
    {
        Code = code;
        Message = message;
        Severity = severity;
        Exception = exception;
        IsRetryable = isRetryable;
    }

    public static LauncherError Info(string code, string message) =>
        new(code, message, ErrorSeverity.Info, null, false);

    public static LauncherError Warning(string code, string message) =>
        new(code, message, ErrorSeverity.Warning, null, false);

    public static LauncherError Error(string code, string message, Exception? exception = null, bool isRetryable = false) =>
        new(code, message, ErrorSeverity.Error, exception, isRetryable);

    public static LauncherError Critical(string code, string message, Exception? exception = null) =>
        new(code, message, ErrorSeverity.Critical, exception, false);

    public override string ToString() =>
        $"[{Code}] {Message}" + (Exception != null ? $" (Exception: {Exception.Message})" : string.Empty);
}

public sealed class Result<T>
{
    public bool IsSuccess { get; }
    public T? Value { get; }
    public LauncherError? Error { get; }

    private Result(bool isSuccess, T? value, LauncherError? error)
    {
        IsSuccess = isSuccess;
        Value = value;
        Error = error;
    }

    public static Result<T> Success(T value) => new(true, value, null);
    public static Result<T> Failure(LauncherError error) => new(false, default, error);

    public void Deconstruct(out bool isSuccess, out T? value, out LauncherError? error)
    {
        isSuccess = IsSuccess;
        value = Value;
        error = Error;
    }
}

public sealed class Result
{
    public bool IsSuccess { get; }
    public LauncherError? Error { get; }

    private Result(bool isSuccess, LauncherError? error)
    {
        IsSuccess = isSuccess;
        Error = error;
    }

    public static Result Success() => new(true, null);
    public static Result Failure(LauncherError error) => new(false, error);

    public void Deconstruct(out bool isSuccess, out LauncherError? error)
    {
        isSuccess = IsSuccess;
        error = Error;
    }
}
