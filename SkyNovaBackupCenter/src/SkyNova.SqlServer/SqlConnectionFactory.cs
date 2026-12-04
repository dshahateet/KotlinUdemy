using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.SqlServer;

/// <summary>
/// Builds <see cref="SqlConnection"/> instances for a <see cref="SqlServerRegistration"/>.
/// The SQL login password is resolved from <see cref="ISecretStore"/> (via <see cref="SqlServerRegistration.PasswordSecretRef"/>)
/// or supplied explicitly (connection test before the registration is saved). Passwords are never logged.
/// </summary>
public sealed partial class SqlConnectionFactory
{
    /// <summary>Application name reported to SQL Server (visible in sys.dm_exec_sessions / Profiler).</summary>
    public const string ApplicationName = "SkyNova Backup Center";

    private readonly ISecretStore _secrets;

    public SqlConnectionFactory(ISecretStore secrets)
    {
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
    }

    /// <summary>Builds the connection string, resolving the password from the secret store when SQL authentication is used.</summary>
    public async Task<SqlConnectionStringBuilder> BuildAsync(SqlServerRegistration server, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        string? password = null;
        if (server.AuthMode == SqlAuthMode.SqlServer)
        {
            if (string.IsNullOrWhiteSpace(server.PasswordSecretRef))
                throw new SqlServerConfigurationException($"Server '{server.DisplayName}' uses SQL authentication but has no stored password reference.");
            password = await _secrets.GetAsync(server.PasswordSecretRef!, ct).ConfigureAwait(false)
                ?? throw new SqlServerConfigurationException($"The stored password for server '{server.DisplayName}' was not found in the secret store.");
        }
        return Build(server, password);
    }

    /// <summary>
    /// Builds the connection string with an explicit plaintext password (used by the server editor's "Test connection" before saving).
    /// The password is ignored for Windows authentication.
    /// </summary>
    public SqlConnectionStringBuilder Build(SqlServerRegistration server, string? password)
    {
        ArgumentNullException.ThrowIfNull(server);
        var dataSource = server.DataSource;
        if (string.IsNullOrWhiteSpace(dataSource))
            throw new SqlServerConfigurationException("The server registration has neither a server name nor an IP address.");

        var b = new SqlConnectionStringBuilder
        {
            DataSource = dataSource,
            InitialCatalog = "master",
            ApplicationName = ApplicationName,
            ConnectTimeout = server.ConnectionTimeoutSeconds > 0 ? server.ConnectionTimeoutSeconds : 15,
            CommandTimeout = server.CommandTimeoutSeconds >= 0 ? server.CommandTimeoutSeconds : 0,
            Encrypt = server.Encrypt switch
            {
                SqlEncryptMode.Optional => SqlConnectionEncryptOption.Optional,
                SqlEncryptMode.Strict => SqlConnectionEncryptOption.Strict,
                _ => SqlConnectionEncryptOption.Mandatory,
            },
            // Strict (TDS 8) always validates the certificate; TrustServerCertificate is not honoured there.
            TrustServerCertificate = server.Encrypt != SqlEncryptMode.Strict && server.TrustServerCertificate,
            Pooling = true,
            MultiSubnetFailover = false,
            PersistSecurityInfo = false,
        };
        if (!string.IsNullOrWhiteSpace(server.HostNameInCertificate))
            b.HostNameInCertificate = server.HostNameInCertificate;

        if (server.AuthMode == SqlAuthMode.Windows)
        {
            b.IntegratedSecurity = true;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(server.Username))
                throw new SqlServerConfigurationException($"Server '{server.DisplayName}' uses SQL authentication but no login name is configured.");
            b.IntegratedSecurity = false;
            b.UserID = server.Username;
            b.Password = password ?? "";
        }
        return b;
    }

    /// <summary>Creates and opens a connection (password from the secret store).</summary>
    public async Task<SqlConnection> OpenAsync(SqlServerRegistration server, CancellationToken ct = default)
    {
        var b = await BuildAsync(server, ct).ConfigureAwait(false);
        return await OpenAsync(b, ct).ConfigureAwait(false);
    }

    /// <summary>Creates and opens a connection from a prepared builder; the connection is disposed on failure.</summary>
    public static async Task<SqlConnection> OpenAsync(SqlConnectionStringBuilder builder, CancellationToken ct = default)
    {
        var conn = new SqlConnection(builder.ConnectionString);
        try
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Removes password values from any text that may contain a connection string.</summary>
    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        return PasswordPattern().Replace(text, m => m.Groups["key"].Value + "=******");
    }

    [GeneratedRegex(@"(?<key>\b(?:password|pwd)\s*)=\s*(?:""[^""]*""|'[^']*'|\{[^}]*\}|[^;]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PasswordPattern();
}

/// <summary>The registration is incomplete or inconsistent (e.g. missing password reference).</summary>
public sealed class SqlServerConfigurationException(string message) : InvalidOperationException(message);
