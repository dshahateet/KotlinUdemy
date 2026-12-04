using System.Reflection;
using System.Text.Json;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using SkyNova.Ipc.Contracts;
using SkyNova.Ipc.Transport;

namespace SkyNova.Ipc.Tests;

public class ApiDispatcherTests
{
    private static CallerContext As(UserRole role) => new(@"CORP\user", role, false);

    private static IpcRequest Req(string method, params object?[] args) => new()
    {
        Id = 7, Method = method,
        Args = args.Select(a => JsonSerializer.SerializeToElement(a, a?.GetType() ?? typeof(object), IpcJson.Options)).ToArray(),
    };

    [Fact]
    public async Task Allowed_call_is_dispatched_with_arguments_and_result()
    {
        var (api, fake) = FakeApi.Create();
        var serverId = Guid.NewGuid();
        fake.Handlers["GetDatabasesAsync"] = a => new List<DatabaseRow> { new() { Info = new DatabaseInfo { Name = "Sales", ServerId = (Guid)a[0]! }, Protection = ProtectionStatus.AtRisk } };
        var d = new ApiDispatcher(api);

        var resp = await d.DispatchAsync(Req("GetDatabasesAsync", serverId), As(UserRole.ReadOnlyViewer));

        Assert.True(resp.Ok, resp.Error);
        Assert.Equal(7, resp.Id);
        var call = Assert.Single(fake.Calls);
        Assert.Equal("GetDatabasesAsync", call.Method);
        Assert.Equal(serverId, call.Args[0]);
        var rows = resp.Result!.Value.Deserialize<List<DatabaseRow>>(IpcJson.Options)!;
        Assert.Equal("Sales", rows.Single().Info.Name);
        Assert.Equal(serverId, rows.Single().Info.ServerId);
        Assert.Contains("\"AtRisk\"", resp.Result.Value.GetRawText());
    }

    [Fact]
    public async Task Higher_role_may_call_lower_role_methods()
    {
        var (api, fake) = FakeApi.Create();
        var d = new ApiDispatcher(api);
        Assert.True((await d.DispatchAsync(Req("GetPlansAsync"), As(UserRole.Administrator))).Ok);
        Assert.True((await d.DispatchAsync(Req("CancelJobAsync", Guid.NewGuid()), As(UserRole.BackupOperator))).Ok);
        Assert.Equal(2, fake.Calls.Count);
    }

    [Fact]
    public async Task Void_methods_return_ok_with_no_result()
    {
        var (api, _) = FakeApi.Create();
        var resp = await new ApiDispatcher(api).DispatchAsync(Req("DeletePlanAsync", Guid.NewGuid()), As(UserRole.Administrator));
        Assert.True(resp.Ok);
        Assert.Null(resp.Result);
    }

    [Theory]
    [InlineData("DeletePlanAsync", UserRole.BackupOperator)]       // Administrator
    [InlineData("SaveUserAsync", UserRole.RestoreOperator)]        // Administrator
    [InlineData("BackupNowAsync", UserRole.RestoreOperator)]       // BackupOperator
    [InlineData("StartRestoreAsync", UserRole.ReadOnlyViewer)]     // RestoreOperator
    [InlineData("GetAuditAsync", UserRole.BackupOperator)]         // Administrator
    public async Task Call_above_callers_role_is_refused_and_never_reaches_the_implementation(string method, UserRole role)
    {
        var (api, fake) = FakeApi.Create();
        var m = typeof(IBackupCenterApi).GetMethod(method)!;
        var args = m.GetParameters().Select(p => (object?)null).ToArray();
        var resp = await new ApiDispatcher(api).DispatchAsync(Req(method, args), As(role));

        Assert.False(resp.Ok);
        Assert.Equal("Unauthorized", resp.ErrorType);
        Assert.Contains(ApiDispatcher.RequiredRole(m).ToString(), resp.Error);
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task Every_api_method_declares_a_role_and_is_refused_below_it()
    {
        var (api, fake) = FakeApi.Create();
        var d = new ApiDispatcher(api);
        foreach (var m in typeof(IBackupCenterApi).GetMethods())
        {
            Assert.NotNull(m.GetCustomAttribute<RequiresRoleAttribute>());
            var required = ApiDispatcher.RequiredRole(m);
            if (required == UserRole.ReadOnlyViewer) continue;
            var below = required - 1;
            var resp = await d.DispatchAsync(new IpcRequest { Id = 1, Method = m.Name, Args = m.GetParameters().Select(_ => JsonSerializer.SerializeToElement<object?>(null)).ToArray() }, As(below));
            Assert.False(resp.Ok, m.Name);
            Assert.Equal("Unauthorized", resp.ErrorType);
        }
        Assert.Empty(fake.Calls);
        Assert.Equal(typeof(IBackupCenterApi).GetMethods().Length, ApiDispatcher.MethodNames.Count);
    }

    [Fact]
    public async Task Sensitive_methods_require_administrator()
    {
        foreach (var name in new[] { "SaveUserAsync", "DeleteUserAsync", "GetAuditAsync", "ExportRecoveryKitAsync", "ImportRecoveryKitAsync",
                     "RequestOverwriteApprovalAsync", "SaveServerAsync", "ExportConfigurationAsync", "ImportConfigurationAsync", "DeleteServerAsync" })
            Assert.Equal(UserRole.Administrator, ApiDispatcher.RequiredRole(typeof(IBackupCenterApi).GetMethod(name)!));
        await Task.CompletedTask;
    }

    [Fact]
    public void Method_without_attribute_defaults_to_administrator()
        => Assert.Equal(UserRole.Administrator, ApiDispatcher.RequiredRole(typeof(object).GetMethod(nameof(ToString))!));

    [Theory]
    [InlineData("DropAllDatabases")]
    [InlineData("getplansasync")]   // method names are case-sensitive
    [InlineData("")]
    [InlineData("ToString")]        // not part of the interface
    public async Task Unknown_methods_are_refused(string method)
    {
        var (api, fake) = FakeApi.Create();
        var resp = await new ApiDispatcher(api).DispatchAsync(new IpcRequest { Id = 3, Method = method }, As(UserRole.Administrator));
        Assert.False(resp.Ok);
        Assert.Equal("NotFound", resp.ErrorType);
        Assert.Equal(3, resp.Id);
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task Malformed_request_with_null_method_or_args_gets_an_error_response()
    {
        var (api, fake) = FakeApi.Create();
        var d = new ApiDispatcher(api);
        var nullMethod = JsonSerializer.Deserialize<IpcRequest>("{\"id\":5,\"method\":null}", IpcJson.Options)!;
        var r1 = await d.DispatchAsync(nullMethod, As(UserRole.Administrator));
        Assert.False(r1.Ok);
        Assert.Equal("NotFound", r1.ErrorType);

        var nullArgs = JsonSerializer.Deserialize<IpcRequest>("{\"id\":6,\"method\":\"DeletePlanAsync\",\"args\":null}", IpcJson.Options)!;
        var r2 = await d.DispatchAsync(nullArgs, As(UserRole.Administrator));
        Assert.False(r2.Ok);
        Assert.Equal("BadRequest", r2.ErrorType);
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task Wrong_argument_count_is_a_bad_request()
    {
        var (api, fake) = FakeApi.Create();
        var resp = await new ApiDispatcher(api).DispatchAsync(Req("DeletePlanAsync"), As(UserRole.Administrator));
        Assert.False(resp.Ok);
        Assert.Equal("BadRequest", resp.ErrorType);
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task Undeserializable_argument_is_a_bad_request()
    {
        var (api, fake) = FakeApi.Create();
        var req = new IpcRequest { Id = 1, Method = "DeletePlanAsync", Args = new[] { JsonSerializer.SerializeToElement("not-a-guid") } };
        var resp = await new ApiDispatcher(api).DispatchAsync(req, As(UserRole.Administrator));
        Assert.False(resp.Ok);
        Assert.Equal("BadRequest", resp.ErrorType);
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task Null_argument_is_passed_as_null()
    {
        var (api, fake) = FakeApi.Create();
        var resp = await new ApiDispatcher(api).DispatchAsync(Req("GetDatabasesAsync", new object?[] { null }), As(UserRole.ReadOnlyViewer));
        Assert.True(resp.Ok, resp.Error);
        Assert.Null(Assert.Single(fake.Calls).Args[0]);
    }

    [Fact]
    public async Task Async_exception_is_returned_as_error_without_stack_trace()
    {
        var (api, fake) = FakeApi.Create();
        fake.Handlers["DeletePlanAsync"] = _ => Throwing();
        var resp = await new ApiDispatcher(api).DispatchAsync(Req("DeletePlanAsync", Guid.NewGuid()), As(UserRole.Administrator));
        AssertCleanError(resp, "InvalidOperationException", "Plan is in use.");

        static async Task Throwing() { await Task.Yield(); throw new InvalidOperationException("Plan is in use."); }
    }

    [Fact]
    public async Task Synchronous_exception_is_unwrapped_and_returned_without_stack_trace()
    {
        var (api, fake) = FakeApi.Create();
        fake.Handlers["GetPlansAsync"] = _ => throw new UnauthorizedAccessException("No access to D:\\Stage");
        var resp = await new ApiDispatcher(api).DispatchAsync(Req("GetPlansAsync"), As(UserRole.ReadOnlyViewer));
        AssertCleanError(resp, "UnauthorizedAccessException", "No access to D:\\Stage");
    }

    private static void AssertCleanError(IpcResponse resp, string type, string message)
    {
        Assert.False(resp.Ok);
        Assert.Equal(type, resp.ErrorType);
        Assert.Equal(message, resp.Error);
        Assert.Null(resp.Result);
        var json = JsonSerializer.Serialize(resp, IpcJson.Options);
        Assert.DoesNotContain(" at ", json);
        Assert.DoesNotContain("StackTrace", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(".cs:line", json);
        Assert.DoesNotContain("TargetInvocationException", json);
    }

    [Fact]
    public async Task Caller_scope_is_set_during_the_call_and_cleared_after()
    {
        var (api, fake) = FakeApi.Create();
        CallerContext? seen = null;
        fake.Handlers["WhoAmIAsync"] = _ => { seen = CallerScope.Current; return new CallerInfo { AccountName = CallerScope.UserName }; };
        var caller = new CallerContext(@"CORP\carol", UserRole.BackupOperator, true);
        var resp = await new ApiDispatcher(api).DispatchAsync(Req("WhoAmIAsync"), caller);
        Assert.True(resp.Ok);
        Assert.Equal(caller, seen);
        Assert.Equal(@"CORP\carol", resp.Result!.Value.Deserialize<CallerInfo>(IpcJson.Options)!.AccountName);
        Assert.Null(CallerScope.Current);
        Assert.Equal("system", CallerScope.UserName);
    }
}
