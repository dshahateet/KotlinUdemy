using SkyNova.Core.Model;
using SkyNova.Security.Audit;
using SkyNova.Security.Policy;

namespace SkyNova.Security.Tests;

public class RedactorTests
{
    [Theory]
    [InlineData("Server=sql01;Database=Sales;User Id=sa;Password=S3cr3t!;Encrypt=True", "Password=***;", "S3cr3t!")]
    [InlineData("Data Source=x;pwd=hunter2", "pwd=***", "hunter2")]
    [InlineData("Server=x;Password=\"a;b c\";Trusted=no", "Password=***;", "a;b c")]
    [InlineData("Server=x;Password='q w e';", "Password=***;", "q w e")]
    [InlineData("Server=x;Password={br;aced};", "Password=***;", "br;aced")]
    [InlineData("Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.abc-DEF_123", "Bearer ***", "eyJhbGci")]
    [InlineData("Authorization: Basic dXNlcjpwYXNz", "Basic ***", "dXNlcjpwYXNz")]
    [InlineData("grant_type=refresh_token&refresh_token=0.AXoA-very-long&client_id=abc", "refresh_token=***", "0.AXoA-very-long")]
    [InlineData("client_id=abc&client_secret=Zx9~secret&scope=files", "client_secret=***", "Zx9~secret")]
    [InlineData("{\"access_token\":\"tok123\",\"refresh_token\":\"rt\\\"456\",\"expires_in\":3600}", "\"refresh_token\":\"***\"", "tok123")]
    [InlineData("https://upload.example.com/x?sv=2024&sig=AbC%2Bd&se=1", "sig=***", "AbC%2Bd")]
    [InlineData("smtp://mailer:p4ssw0rd@smtp.example.com:587", "mailer:***@", "p4ssw0rd")]
    [InlineData("POST https://api.telegram.org/bot123456789:AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw/sendMessage", "/bot***/sendMessage", "AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw")]
    public void Redacts(string input, string expectedFragment, string secret)
    {
        var output = SecretRedactor.Redact(input)!;
        Assert.Contains(expectedFragment, output);
        Assert.DoesNotContain(secret, output);
    }

    [Theory]
    [InlineData("Backup of Sales completed in 12 s (3.2 GB).")]
    [InlineData("Server=sql01;Database=Sales;Integrated Security=true")]
    [InlineData("The token bucket is full")]
    public void LeavesHarmlessTextAlone(string input) => Assert.Equal(input, SecretRedactor.Redact(input));

    [Fact]
    public void NullAndKnownSecrets()
    {
        Assert.Null(SecretRedactor.Redact(null));
        Assert.Equal("login failed for *** on host", SecretRedactor.Redact("login failed for MyPlainSecret on host", ["MyPlainSecret", null, ""]));
    }

    [Fact]
    public void PasswordPolicy_Rules()
    {
        Assert.True(PasswordPolicy.Validate("correct horse battery").IsValid);
        Assert.False(PasswordPolicy.Validate("short").IsValid);
        Assert.False(PasswordPolicy.Validate("abababababababab").IsValid);
        Assert.False(PasswordPolicy.Validate(null).IsValid);
        Assert.Equal(12, PasswordPolicy.MinimumPassphraseLength);
    }

    [Fact]
    public void RolePolicy_Matrix()
    {
        Assert.True(RolePolicy.IsAllowed(UserRole.Administrator, SecuredOperation.ExportRecoveryKit));
        Assert.True(RolePolicy.IsAllowed(UserRole.ReadOnlyViewer, SecuredOperation.ViewDashboard));
        Assert.False(RolePolicy.IsAllowed(UserRole.ReadOnlyViewer, SecuredOperation.RunBackupNow));
        Assert.True(RolePolicy.IsAllowed(UserRole.BackupOperator, SecuredOperation.RunBackupNow));
        Assert.False(RolePolicy.IsAllowed(UserRole.BackupOperator, SecuredOperation.Restore));
        Assert.True(RolePolicy.IsAllowed(UserRole.RestoreOperator, SecuredOperation.Restore));
        Assert.False(RolePolicy.IsAllowed(UserRole.RestoreOperator, SecuredOperation.ManageEncryptionKeys));
        Assert.Throws<UnauthorizedAccessException>(() => RolePolicy.Demand(UserRole.BackupOperator, SecuredOperation.ManageUsers));
    }
}

public class AuditHashChainTests
{
    private static readonly DateTimeOffset T = new(2026, 12, 4, 8, 30, 15, 123, TimeSpan.FromHours(3));

    [Fact]
    public void IsDeterministic_LowerHex_AndKnownValue()
    {
        var h1 = AuditHashChain.ComputeChainHash(null, T, "DOMAIN\\admin", "Plan.Update", "Plan Sales", "Level=High", true);
        var h2 = AuditHashChain.ComputeChainHash("", T.ToUniversalTime(), "DOMAIN\\admin", "Plan.Update", "Plan Sales", "Level=High", true);
        Assert.Equal(h1, h2);
        Assert.Matches("^[0-9a-f]{64}$", h1);
        Assert.Equal("skynova-audit-v1|0:|24:2026-12-04T05:30:15.123Z|12:DOMAIN\\admin|11:Plan.Update|10:Plan Sales|10:Level=High|1:1",
            AuditHashChain.CanonicalString(null, T, "DOMAIN\\admin", "Plan.Update", "Plan Sales", "Level=High", true));
        var expected = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            "skynova-audit-v1|0:|24:2026-12-04T05:30:15.123Z|12:DOMAIN\\admin|11:Plan.Update|10:Plan Sales|10:Level=High|1:1")));
        Assert.Equal(expected, h1);
    }

    [Fact]
    public void EveryFieldAffectsHash_AndFieldsAreUnambiguous()
    {
        var baseHash = AuditHashChain.ComputeChainHash("ab", T, "u", "a", "t", "d", true);
        Assert.NotEqual(baseHash, AuditHashChain.ComputeChainHash("ac", T, "u", "a", "t", "d", true));
        Assert.NotEqual(baseHash, AuditHashChain.ComputeChainHash("ab", T.AddMilliseconds(1), "u", "a", "t", "d", true));
        Assert.NotEqual(baseHash, AuditHashChain.ComputeChainHash("ab", T, "u2", "a", "t", "d", true));
        Assert.NotEqual(baseHash, AuditHashChain.ComputeChainHash("ab", T, "u", "a2", "t", "d", true));
        Assert.NotEqual(baseHash, AuditHashChain.ComputeChainHash("ab", T, "u", "a", null, "d", true));
        Assert.NotEqual(baseHash, AuditHashChain.ComputeChainHash("ab", T, "u", "a", "t", "d", false));
        // shifting a separator between fields must change the hash
        Assert.NotEqual(AuditHashChain.ComputeChainHash(null, T, "u|1:x", "a", null, null, true),
                        AuditHashChain.ComputeChainHash(null, T, "u", "x|1:a", null, null, true));
        // sub-millisecond differences are intentionally ignored (DB round-trip safety)
        Assert.Equal(baseHash, AuditHashChain.ComputeChainHash("ab", T.AddTicks(5), "u", "a", "t", "d", true));
    }

    [Fact]
    public void FindFirstTampered_DetectsModification()
    {
        var entries = new List<AuditEntry>();
        string? prev = null;
        for (var i = 1; i <= 5; i++)
        {
            var e = new AuditEntry { Id = i, TimestampUtc = T.AddMinutes(i), User = "u", Action = "act" + i, Target = "t", Detail = null, Success = true };
            e.ChainHash = AuditHashChain.ComputeChainHash(prev, e);
            prev = e.ChainHash;
            entries.Add(e);
        }
        Assert.Null(AuditHashChain.FindFirstTampered(entries));
        entries[2].Detail = "edited";
        Assert.Equal(3, AuditHashChain.FindFirstTampered(entries));
        entries[2].Detail = null;
        entries.RemoveAt(1);
        Assert.Equal(3, AuditHashChain.FindFirstTampered(entries));
    }
}
