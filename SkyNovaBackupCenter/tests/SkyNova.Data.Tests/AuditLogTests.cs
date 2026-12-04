namespace SkyNova.Data.Tests;

public sealed class AuditLogTests : IAsyncLifetime
{
    private readonly TempDatabase _t = new();
    public ValueTask InitializeAsync() => _t.InitializeAsync();
    public ValueTask DisposeAsync() => _t.DisposeAsync();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<AuditLog> SeedAsync(int count = 5)
    {
        var log = new AuditLog(_t.Db);
        for (var i = 1; i <= count; i++)
            await log.WriteAsync(@"CORP\admin", "Plan.Update", $"plan-{i}", i % 2 == 0 ? null : $"detail {i}", success: i != 3, Ct);
        return log;
    }

    private int Exec(string sql)
    {
        using var c = _t.OpenRaw();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteNonQuery();
    }

    [Fact]
    public async Task Empty_log_verifies()
        => Assert.Null(await new AuditLog(_t.Db).VerifyChainAsync(Ct));

    [Fact]
    public async Task Intact_chain_verifies_and_entries_are_returned_newest_first()
    {
        var log = await SeedAsync();
        Assert.Null(await log.VerifyChainAsync(Ct));

        var entries = await log.QueryAsync(null, null, 100, Ct);
        Assert.Equal(5, entries.Count);
        Assert.Equal(new[] { "plan-5", "plan-4", "plan-3", "plan-2", "plan-1" }, entries.Select(e => e.Target));
        Assert.False(entries.Single(e => e.Target == "plan-3").Success);
        Assert.Null(entries.Single(e => e.Target == "plan-2").Detail);
        Assert.All(entries, e => Assert.Matches("^[0-9a-f]{64}$", e.ChainHash!));
        Assert.Equal(5, entries.Select(e => e.ChainHash).Distinct().Count());
        Assert.Equal(2, (await log.QueryAsync(null, null, 2, Ct)).Count);
    }

    [Fact]
    public async Task Each_hash_chains_to_the_previous_one()
    {
        var log = await SeedAsync(3);
        var e = (await log.QueryAsync(null, null, 10, Ct)).OrderBy(x => x.Id).ToList();
        string? prev = null;
        foreach (var x in e)
        {
            // recompute from the stored timestamp text, exactly as persisted
            using var c = _t.OpenRaw();
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT ts FROM audit WHERE id={x.Id}";
            var ts = (string)cmd.ExecuteScalar()!;
            Assert.Equal(AuditLog.ComputeHash(prev, ts, x.User, x.Action, x.Target, x.Detail, x.Success), x.ChainHash);
            prev = x.ChainHash;
        }
    }

    [Theory]
    [InlineData("UPDATE audit SET detail='nothing to see' WHERE id=3")]
    [InlineData("UPDATE audit SET success=1 WHERE id=3")]
    [InlineData("UPDATE audit SET user='CORP\\intruder' WHERE id=3")]
    [InlineData("UPDATE audit SET ts='2020-01-01T00:00:00.0000000Z' WHERE id=3")]
    [InlineData("UPDATE audit SET target=NULL WHERE id=3")]
    public async Task Tampering_with_a_row_is_detected_at_that_row(string sql)
    {
        var log = await SeedAsync();
        Assert.Equal(1, Exec(sql));
        Assert.Equal(3L, await log.VerifyChainAsync(Ct));
    }

    [Fact]
    public async Task Deleting_a_row_breaks_the_chain_at_the_next_row()
    {
        var log = await SeedAsync();
        Exec("DELETE FROM audit WHERE id=2");
        Assert.Equal(3L, await log.VerifyChainAsync(Ct));
    }

    [Fact]
    public async Task Recomputing_one_hash_is_not_enough_to_hide_tampering()
    {
        var log = await SeedAsync();
        // attacker edits row 2 and fixes its hash, but cannot fix row 3 without rewriting the rest of the chain
        Exec("UPDATE audit SET detail='forged' WHERE id=2");
        string prevHash, ts, user, action, target; bool success;
        using (var c = _t.OpenRaw())
        {
            using var q = c.CreateCommand();
            q.CommandText = "SELECT (SELECT chain_hash FROM audit WHERE id=1), ts, user, action, target, success FROM audit WHERE id=2";
            using var r = q.ExecuteReader();
            r.Read();
            prevHash = r.GetString(0); ts = r.GetString(1); user = r.GetString(2); action = r.GetString(3); target = r.GetString(4); success = r.GetInt64(5) == 1;
        }
        var forged = AuditLog.ComputeHash(prevHash, ts, user, action, target, "forged", success);
        Exec($"UPDATE audit SET chain_hash='{forged}' WHERE id=2");
        Assert.Equal(3L, await log.VerifyChainAsync(Ct));
    }

    [Fact]
    public async Task Concurrent_writes_keep_the_chain_valid()
    {
        var log = new AuditLog(_t.Db);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => log.WriteAsync("u", "a", i.ToString(), null, true, Ct)));
        Assert.Null(await log.VerifyChainAsync(Ct));
        Assert.Equal(20, (await log.QueryAsync(null, null, 100, Ct)).Count);
    }

    [Fact]
    public async Task Query_filters_by_time_range()
    {
        var log = await SeedAsync(2);
        var future = DateTimeOffset.UtcNow.AddDays(1);
        Assert.Empty(await log.QueryAsync(future, null, 100, Ct));
        Assert.Equal(2, (await log.QueryAsync(DateTimeOffset.UtcNow.AddMinutes(-5), future, 100, Ct)).Count);
        Assert.Empty(await log.QueryAsync(null, DateTimeOffset.UtcNow.AddDays(-1), 100, Ct));
    }
}
