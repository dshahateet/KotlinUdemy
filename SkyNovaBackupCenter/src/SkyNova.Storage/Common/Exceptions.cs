using SkyNova.Core.Model;

namespace SkyNova.Storage;

/// <summary>
/// The stored OAuth authorization of a cloud account is no longer usable (revoked, expired, password changed, consent withdrawn).
/// The account must be re-authorized interactively. The engine should raise <c>NotificationEvent.CloudAuthExpired</c>.
/// </summary>
public sealed class CloudAuthExpiredException : Exception
{
    public CloudAuthExpiredException(Guid accountId, DestinationKind provider, string message, Exception? inner = null)
        : base(message, inner)
    {
        AccountId = accountId;
        Provider = provider;
    }

    public Guid AccountId { get; }
    public DestinationKind Provider { get; }
}

/// <summary>The destination already contains a file with the target name. Providers never overwrite existing backups.</summary>
public sealed class DestinationFileExistsException(string message) : IOException(message);

/// <summary>The remote copy does not match the local file (size or provider checksum mismatch detected during upload).</summary>
public sealed class StorageIntegrityException(string message) : IOException(message);

/// <summary>A non-transient error returned by a remote storage service. Never contains tokens or upload URLs.</summary>
public class StorageProviderException : Exception
{
    public StorageProviderException(string message, int? statusCode = null, string? errorCode = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
    }

    /// <summary>HTTP status code, when the error came from an HTTP response.</summary>
    public int? StatusCode { get; }
    /// <summary>Provider error code (e.g. Graph "nameAlreadyExists", Google "storageQuotaExceeded").</summary>
    public string? ErrorCode { get; }
}

/// <summary>Connecting to an SMB share failed. <see cref="Win32Error"/> holds the WNet error code.</summary>
public sealed class NetworkShareException(string message, int win32Error) : IOException(message)
{
    public int Win32Error { get; } = win32Error;
}

/// <summary>Raised by HTTP helpers for transient failures (429/5xx) so retry loops can honor Retry-After.</summary>
public sealed class TransientHttpException(string message, int statusCode, TimeSpan? retryAfter) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
