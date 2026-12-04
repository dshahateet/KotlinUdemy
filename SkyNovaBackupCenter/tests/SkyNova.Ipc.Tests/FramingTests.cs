using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using SkyNova.Ipc.Contracts;
using SkyNova.Ipc.Transport;

namespace SkyNova.Ipc.Tests;

public class FramingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Request_round_trips_through_a_frame()
    {
        var ms = new MemoryStream();
        var req = new IpcRequest
        {
            Id = 42, Method = "GetDatabasesAsync",
            Args = new[] { JsonSerializer.SerializeToElement<Guid?>(Guid.Parse("11111111-2222-3333-4444-555555555555"), IpcJson.Options) },
        };
        await Framing.WriteAsync(ms, req, new SemaphoreSlim(1, 1), Ct);

        var bytes = ms.ToArray();
        var len = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        Assert.Equal(bytes.Length - 4, len);                          // int32 LE length prefix
        var json = Encoding.UTF8.GetString(bytes, 4, len);
        Assert.Contains("\"method\":\"GetDatabasesAsync\"", json);   // camelCase web defaults

        ms.Position = 0;
        var back = await Framing.ReadAsync<IpcRequest>(ms, Ct);
        Assert.NotNull(back);
        Assert.Equal(42, back.Id);
        Assert.Equal("GetDatabasesAsync", back.Method);
        Assert.Equal("11111111-2222-3333-4444-555555555555", back.Args.Single().GetString());
    }

    [Fact]
    public async Task Several_frames_are_read_in_order_then_end_of_stream_returns_null()
    {
        var ms = new MemoryStream();
        var gate = new SemaphoreSlim(1, 1);
        for (var i = 1; i <= 3; i++)
            await Framing.WriteAsync(ms, new IpcResponse { Id = i, Ok = i != 2, Error = i == 2 ? "boom" : null }, gate, Ct);
        ms.Position = 0;
        var r1 = await Framing.ReadAsync<IpcResponse>(ms, Ct);
        var r2 = await Framing.ReadAsync<IpcResponse>(ms, Ct);
        var r3 = await Framing.ReadAsync<IpcResponse>(ms, Ct);
        Assert.Equal((1L, true), (r1!.Id, r1.Ok));
        Assert.Equal((2L, false, "boom"), (r2!.Id, r2.Ok, r2.Error));
        Assert.Equal(3L, r3!.Id);
        Assert.Null(await Framing.ReadAsync<IpcResponse>(ms, Ct));
    }

    [Fact]
    public async Task Frames_survive_one_byte_at_a_time_reads()
    {
        var ms = new MemoryStream();
        var ev = new ServiceEvent { Kind = "notification", Notification = new NotificationMessage(NotificationEvent.LowStorage, Severity.Warning, "Low", "قرص ممتلئ") };
        await Framing.WriteAsync(ms, new IpcResponse { Event = JsonSerializer.SerializeToElement(ev, IpcJson.Options) }, new SemaphoreSlim(1, 1), Ct);
        var trickle = new TrickleStream(ms.ToArray());
        var resp = await Framing.ReadAsync<IpcResponse>(trickle, Ct);
        var back = resp!.Event!.Value.Deserialize<ServiceEvent>(IpcJson.Options)!;
        Assert.Equal("قرص ممتلئ", back.Notification!.Body);
        Assert.Equal(NotificationEvent.LowStorage, back.Notification.Event);
    }

    [Fact]
    public async Task Truncated_frame_returns_null()
    {
        var ms = new MemoryStream();
        await Framing.WriteAsync(ms, new IpcRequest { Id = 1, Method = "WhoAmIAsync" }, new SemaphoreSlim(1, 1), Ct);
        var bytes = ms.ToArray();
        Assert.Null(await Framing.ReadAsync<IpcRequest>(new MemoryStream(bytes[..^3]), Ct)); // body cut short
        Assert.Null(await Framing.ReadAsync<IpcRequest>(new MemoryStream(bytes[..2]), Ct));  // header cut short
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(IpcConstants.MaxFrameBytes + 1)]
    [InlineData(int.MaxValue)]
    public async Task Invalid_frame_length_is_rejected_without_allocating(int length)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, length);
        var ex = await Assert.ThrowsAsync<IpcException>(() => Framing.ReadAsync<IpcRequest>(new MemoryStream(header), Ct));
        Assert.Contains("Invalid frame length", ex.Message);
    }

    [Fact]
    public async Task Oversize_message_is_refused_on_write_and_nothing_is_written()
    {
        var ms = new MemoryStream();
        var huge = new IpcResponse { Ok = true, Error = new string('x', IpcConstants.MaxFrameBytes) }; // JSON > limit
        var ex = await Assert.ThrowsAsync<IpcException>(() => Framing.WriteAsync(ms, huge, new SemaphoreSlim(1, 1), Ct));
        Assert.Equal("Message too large.", ex.Message);
        Assert.Equal(0, ms.Length);
    }

    [Fact]
    public async Task Concurrent_writers_do_not_interleave_frames()
    {
        var ms = new MemoryStream();
        var gate = new SemaphoreSlim(1, 1);
        await Task.WhenAll(Enumerable.Range(1, 50).Select(i => Task.Run(() =>
            Framing.WriteAsync(ms, new IpcResponse { Id = i, Error = new string('e', i * 37) }, gate, Ct), Ct)));
        ms.Position = 0;
        var ids = new List<long>();
        while (await Framing.ReadAsync<IpcResponse>(ms, Ct) is { } r)
        {
            Assert.Equal((int)r.Id * 37, r.Error!.Length);
            ids.Add(r.Id);
        }
        Assert.Equal(Enumerable.Range(1, 50).Select(i => (long)i), ids.OrderBy(x => x));
    }

    private sealed class TrickleStream(byte[] data) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
    }
}
