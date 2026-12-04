using Microsoft.Extensions.Logging.Abstractions;
using SkyNova.Core.Model;
using SkyNova.Ipc.Contracts;
using SkyNova.Ipc.Transport;

namespace SkyNova.Ipc.Tests;

/// <summary>
/// End-to-end over a real named pipe. On Linux .NET implements named pipes with Unix domain sockets and PipeServer takes its
/// non-Windows branch (CurrentUserOnly, no ACL, caller = current user). The Windows ACL / impersonation branch is not exercised here.
/// </summary>
public class PipeRoundTripTests
{
    private sealed class FixedRoleAuthorizer(UserRole role) : ICallerAuthorizer
    {
        public string? SeenAccount { get; private set; }
        public Task<CallerContext> AuthorizeAsync(string accountName, IReadOnlyList<string> groupSids, bool isLocalAdministrator, CancellationToken ct)
        {
            SeenAccount = accountName;
            return Task.FromResult(new CallerContext(accountName, role, isLocalAdministrator));
        }
    }

    // Windows reports DOMAIN\user (from the client's token); the non-Windows branch reports the bare user name.
    private static void AssertIsCurrentUser(string? account)
    {
        Assert.NotNull(account);
        var bare = account!.Contains('\\') ? account[(account.LastIndexOf('\\') + 1)..] : account;
        Assert.Equal(Environment.UserName, bare, ignoreCase: true);
    }

    private static string UniquePipe() => "skynova-test-" + Guid.NewGuid().ToString("N")[..12];

    [Fact]
    public async Task Calls_errors_and_events_round_trip_over_the_pipe()
    {
        var ct = TestContext.Current.CancellationToken;
        var (api, fake) = FakeApi.Create();
        fake.Handlers["WhoAmIAsync"] = _ => new CallerInfo { AccountName = CallerScope.UserName, Role = CallerScope.Current!.Role };
        fake.Handlers["GetPlansAsync"] = _ => new List<BackupPlan> { new() { Name = "Nightly", Compression = { Format = ArchiveFormat.Zstd } } };
        fake.Handlers["CancelJobAsync"] = _ => throw new InvalidOperationException("Job already finished.");
        var authorizer = new FixedRoleAuthorizer(UserRole.BackupOperator);
        var pipeName = UniquePipe();

        await using var server = new PipeServer(new ApiDispatcher(api), authorizer, NullLogger<PipeServer>.Instance) { PipeName = pipeName };
        server.Start();
        await using var client = new PipeClient(pipeName) { CallTimeout = TimeSpan.FromSeconds(20) };
        await client.ConnectAsync(TimeSpan.FromSeconds(10), ct);
        Assert.True(client.IsConnected);

        // allowed call with result
        var me = await client.Api.WhoAmIAsync();
        AssertIsCurrentUser(me.AccountName);
        Assert.Equal(UserRole.BackupOperator, me.Role);
        AssertIsCurrentUser(authorizer.SeenAccount);

        var plans = await client.Api.GetPlansAsync();
        Assert.Equal(ArchiveFormat.Zstd, plans.Single().Compression.Format);

        // role check happens on the server
        await Assert.ThrowsAsync<IpcUnauthorizedException>(() => client.Api.DeletePlanAsync(Guid.NewGuid()));
        Assert.DoesNotContain(fake.Calls, c => c.Method == "DeletePlanAsync");

        // remote exception surfaces as IpcException with the remote type, no stack trace
        var ex = await Assert.ThrowsAsync<IpcException>(() => client.Api.CancelJobAsync(Guid.NewGuid()));
        Assert.Equal("Job already finished.", ex.Message);
        Assert.Equal("InvalidOperationException", ex.RemoteType);

        // concurrent calls are matched to their responses by id
        var many = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => client.Api.WhoAmIAsync()));
        Assert.All(many, m => AssertIsCurrentUser(m.AccountName));

        // server push
        var received = new TaskCompletionSource<ServiceEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.EventReceived += e => received.TrySetResult(e);
        server.Broadcast(new ServiceEvent { Kind = "job", Job = new BackupJob { DatabaseName = "Sales", Status = JobStatus.Completed } });
        var ev = await received.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal("job", ev.Kind);
        Assert.Equal(JobStatus.Completed, ev.Job!.Status);
    }

    [Fact]
    public async Task Client_notices_when_the_server_goes_away()
    {
        var ct = TestContext.Current.CancellationToken;
        var (api, _) = FakeApi.Create();
        var pipeName = UniquePipe();
        var server = new PipeServer(new ApiDispatcher(api), new FixedRoleAuthorizer(UserRole.Administrator), NullLogger<PipeServer>.Instance) { PipeName = pipeName };
        server.Start();
        await using var client = new PipeClient(pipeName);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionChanged += up => { if (!up) disconnected.TrySetResult(); };
        await client.ConnectAsync(TimeSpan.FromSeconds(10), ct);
        await client.Api.GetPlansAsync(); // ensures the server registered the connection

        await server.DisposeAsync();
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }
}
