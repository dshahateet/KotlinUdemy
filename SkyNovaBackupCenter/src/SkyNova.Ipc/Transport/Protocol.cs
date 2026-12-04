using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SkyNova.Ipc.Transport;

public static class IpcConstants
{
    /// <summary>Pipe name; the version suffix lets old UIs fail cleanly against a newer service.</summary>
    public const string PipeName = "SkyNova.Backup.Service.v1";
    public const int MaxFrameBytes = 64 * 1024 * 1024;
}

public sealed class IpcRequest
{
    public long Id { get; set; }
    public string Method { get; set; } = "";
    public JsonElement[] Args { get; set; } = Array.Empty<JsonElement>();
}

public sealed class IpcResponse
{
    public long Id { get; set; }
    public bool Ok { get; set; }
    public JsonElement? Result { get; set; }
    public string? Error { get; set; }
    public string? ErrorType { get; set; }
    /// <summary>When set (and Id = 0) the frame is a pushed event.</summary>
    public JsonElement? Event { get; set; }
}

public sealed class IpcException(string message, string? remoteType = null) : Exception(message)
{
    public string? RemoteType { get; } = remoteType;
}

public sealed class IpcUnauthorizedException(string message) : Exception(message);

public static class IpcJson
{
    public static readonly JsonSerializerOptions Options = Create();

    private static JsonSerializerOptions Create()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
        };
        o.Converters.Add(new JsonStringEnumConverter());
        return o;
    }
}

/// <summary>Length-prefixed (int32 LE) UTF-8 JSON frames.</summary>
public static class Framing
{
    public static async Task WriteAsync<T>(Stream stream, T message, SemaphoreSlim writeLock, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, IpcJson.Options);
        if (bytes.Length > IpcConstants.MaxFrameBytes) throw new IpcException("Message too large.");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(header, ct).ConfigureAwait(false);
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally { writeLock.Release(); }
    }

    public static async Task<T?> ReadAsync<T>(Stream stream, CancellationToken ct)
    {
        var header = new byte[4];
        if (!await ReadExactAsync(stream, header, ct).ConfigureAwait(false)) return default;
        var len = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (len <= 0 || len > IpcConstants.MaxFrameBytes) throw new IpcException($"Invalid frame length {len}.");
        var buf = new byte[len];
        if (!await ReadExactAsync(stream, buf, ct).ConfigureAwait(false)) return default;
        return JsonSerializer.Deserialize<T>(buf, IpcJson.Options);
    }

    private static async Task<bool> ReadExactAsync(Stream s, byte[] buffer, CancellationToken ct)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await s.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }
}
