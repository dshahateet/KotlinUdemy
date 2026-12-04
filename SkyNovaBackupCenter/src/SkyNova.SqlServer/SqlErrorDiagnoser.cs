using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Microsoft.Data.SqlClient;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.SqlServer;

/// <summary>Category names used in <see cref="DiagnosisResult.Category"/>.</summary>
public static class DiagnosisCategories
{
    public const string Network = "Network";
    public const string Firewall = "Firewall";
    public const string Dns = "Dns";
    public const string Authentication = "Authentication";
    public const string Permission = "Permission";
    public const string Certificate = "Certificate";
    public const string Instance = "Instance";
    public const string Timeout = "Timeout";
    public const string Database = "Database";
    /// <summary>Backup file / folder cannot be opened or written by the SQL Server service account.</summary>
    public const string BackupDevice = "BackupDevice";
    /// <summary>Backup file is damaged, truncated, not a backup, or from a newer version.</summary>
    public const string BackupMedia = "BackupMedia";
    /// <summary>LSN chain / base problems (differential without base, log gaps).</summary>
    public const string BackupChain = "BackupChain";
    public const string RecoveryModel = "RecoveryModel";
    public const string Restore = "Restore";
    public const string DiskSpace = "DiskSpace";
    public const string Configuration = "Configuration";
    public const string Refused = "Refused";
    public const string Cancelled = "Cancelled";
    public const string Unknown = "Unknown";

    /// <summary>Categories for which DNS/TCP probes add information.</summary>
    public static bool IsConnectivity(string category) =>
        category is Network or Firewall or Dns or Instance or Timeout;
}

/// <summary>
/// Turns SQL Server / network exceptions into an operator-friendly <see cref="DiagnosisResult"/> with concrete suggestions.
/// Never includes passwords: all text is passed through <see cref="SqlConnectionFactory.Redact"/>.
/// </summary>
public static class SqlErrorDiagnoser
{
    private sealed record Rule(string Category, string Message, string[] Suggestions);

    private static readonly string[] NetworkSuggestions =
    [
        "Check the server name / IP address and that it resolves in DNS from the Backup Center machine (nslookup).",
        "For a named instance without an explicit port, make sure the SQL Server Browser service is running and UDP 1434 is open in the firewall; or configure a fixed TCP port and enter it in the registration.",
        "Verify that the TCP/IP protocol is enabled for the instance in SQL Server Configuration Manager (restart the service after changing it).",
        "Make sure the SQL Server TCP port (1433 for a default instance) is allowed through Windows Firewall and any network firewall.",
        "Verify that the instance name is spelled correctly (SELECT @@SERVICENAME on the server).",
    ];

    private static readonly Rule NetworkRule = new(DiagnosisCategories.Network,
        "The SQL Server instance could not be reached over the network (server not found or not accessible).", NetworkSuggestions);

    private static readonly Rule InstanceRule = new(DiagnosisCategories.Instance,
        "The named SQL Server instance could not be located.",
        [
            "Make sure the SQL Server Browser service is running on the server and UDP port 1434 is open in the firewall.",
            "Alternatively configure a static TCP port for the instance and enter it in the registration (SQL Browser is then bypassed).",
            "Check the instance name spelling (Configuration Manager > SQL Server Services shows 'SQL Server (INSTANCENAME)').",
        ]);

    private static readonly Rule TimeoutRule = new(DiagnosisCategories.Timeout,
        "The connection or command timed out.",
        [
            "A firewall may be silently dropping packets to the SQL Server port: check Windows Firewall and network firewalls.",
            "Verify the TCP port; a wrong port on a filtered host times out instead of being refused.",
            "If the server is busy or far away, increase the connection timeout in the server registration.",
        ]);

    private static readonly Rule RefusedRule = new(DiagnosisCategories.Network,
        "The connection was refused or reset by the server host.",
        [
            "The SQL Server service may be stopped: check SQL Server Configuration Manager or services.msc on the server.",
            "Verify the TCP port: nothing is listening on the configured port.",
            "Verify that the TCP/IP protocol is enabled for the instance.",
            "If the connection was reset during login, check encryption settings (Force Encryption / TLS versions) on both sides.",
        ]);

    private static readonly Rule DnsRule = new(DiagnosisCategories.Dns,
        "The server host name could not be resolved.",
        [
            "Check the server name spelling, or use the fully qualified domain name.",
            "Check DNS on the Backup Center machine (nslookup <server>); alternatively enter the IP address in the registration.",
        ]);

    private static readonly Rule CertificateRule = new(DiagnosisCategories.Certificate,
        "The TLS certificate presented by SQL Server is not trusted (or does not match the server name).",
        [
            "Install a certificate issued by a trusted CA on the SQL Server (Configuration Manager > Protocols > Certificate) whose subject/SAN matches the server name you connect with.",
            "If you connect by IP address or alias, set 'Host name in certificate' to the name contained in the certificate.",
            "For lab/test servers only: enable 'Trust server certificate' (this disables server identity validation and is flagged as a security warning).",
            "With Encrypt=Strict (TDS 8.0) the certificate is always validated; use Mandatory if the server does not support TDS 8.0.",
        ]);

    private static readonly Dictionary<int, Rule> Rules = new()
    {
        // ---- connectivity ----
        [53] = NetworkRule,
        [2] = NetworkRule,
        [40] = NetworkRule,
        [-1] = NetworkRule,
        [35] = NetworkRule,
        [26] = InstanceRule,
        [-2] = TimeoutRule,
        [258] = TimeoutRule,
        [10060] = TimeoutRule,
        [121] = TimeoutRule,
        [233] = RefusedRule,
        [10054] = RefusedRule,
        [10061] = RefusedRule,
        [64] = RefusedRule,
        [1225] = RefusedRule,
        [11001] = DnsRule,
        [11004] = DnsRule,
        [-2146893019] = CertificateRule, // SEC_E_UNTRUSTED_ROOT
        [-2146762487] = CertificateRule, // CERT_E_UNTRUSTEDROOT
        [-2146893022] = CertificateRule, // SEC_E_WRONG_PRINCIPAL

        // ---- authentication ----
        [18456] = new(DiagnosisCategories.Authentication, "Login failed for the configured user.",
        [
            "Check the login name and password.",
            "For SQL logins, the server must use 'SQL Server and Windows Authentication mode' (mixed mode); changing it requires a service restart.",
            "Check whether the login is disabled or locked out (password policy).",
            "The exact reason (state code) is only written to the SQL Server error log; ask the DBA to look for error 18456 there.",
        ]),
        [18452] = new(DiagnosisCategories.Authentication, "Login failed: the login is from an untrusted domain and cannot be used with Windows authentication.",
        [
            "The Backup Center service account must be a domain account trusted by the SQL Server's domain (or use SQL authentication).",
            "When the Backup Center and SQL Server are in different, non-trusted domains, use a SQL login instead.",
            "Check SPN/Kerberos configuration if connecting across machines with Windows authentication.",
        ]),
        [18470] = new(DiagnosisCategories.Authentication, "Login failed: the account is disabled.", ["Enable the login (ALTER LOGIN ... ENABLE) or use another account."]),
        [18486] = new(DiagnosisCategories.Authentication, "Login failed: the account is locked out.", ["Unlock the login (ALTER LOGIN ... WITH PASSWORD = ... UNLOCK) and check the password policy."]),
        [18487] = new(DiagnosisCategories.Authentication, "Login failed: the password has expired.", ["Change the login's password and update it in the Backup Center."]),
        [18488] = new(DiagnosisCategories.Authentication, "Login failed: the password must be changed.", ["Change the login's password and update it in the Backup Center."]),
        [4060] = new(DiagnosisCategories.Database, "Cannot open the database requested by the login.",
        [
            "Check that the database exists and is ONLINE.",
            "Check that the login has a user mapped in the database, or that its default database is accessible.",
        ]),
        [4064] = new(DiagnosisCategories.Database, "Cannot open the login's default database.", ["Change the login's default database to master or grant access to it."]),

        // ---- permissions ----
        [229] = PermissionRule("The permission was denied on an object."),
        [262] = PermissionRule("The permission is denied in the database."),
        [297] = PermissionRule("The user does not have permission to perform this action."),
        [300] = PermissionRule("VIEW SERVER STATE permission was denied."),
        [15247] = PermissionRule("The user does not have permission to perform this action."),
        [3110] = PermissionRule("The user does not have permission to RESTORE the database (requires CREATE DATABASE / dbcreator, or db_owner of an existing target)."),
        [916] = PermissionRule("The login cannot access the database under the current security context."),

        // ---- backup / restore ----
        [3201] = new(DiagnosisCategories.BackupDevice, "SQL Server cannot open the backup file/device.",
        [
            "The SQL Server SERVICE ACCOUNT (not the Backup Center account) must have write permission (backup) or read permission (restore) on the folder.",
            "For a UNC share, the service account must be a domain account, a gMSA or the computer account (DOMAIN\\SERVER$); local virtual accounts (NT Service\\MSSQLSERVER) authenticate as the computer account. Grant both share and NTFS permissions.",
            "Check that the folder exists — BACKUP does not create folders — and that the path is written as SQL Server sees it (drive letters are local to the SQL Server machine).",
            "The operating system error in the technical details (e.g. 5 = access denied, 3 = path not found, 53 = network path not found) identifies the cause.",
        ]),
        [3634] = new(DiagnosisCategories.BackupDevice, "The operating system returned an error while SQL Server accessed a file.",
            ["Check the OS error code in the technical details and the permissions of the SQL Server service account on the folder."]),
        [5120] = new(DiagnosisCategories.BackupDevice, "SQL Server cannot open a physical database file (operating system error).",
            ["Check that the data/log folder exists and that the SQL Server service account has full control on it."]),
        [5133] = new(DiagnosisCategories.BackupDevice, "SQL Server could not resolve the directory of a database file.",
            ["Check that the data/log folder exists on the SQL Server machine (paths are evaluated on the server, not on the Backup Center)."]),
        [3241] = new(DiagnosisCategories.BackupMedia, "The backup file is not a valid backup set (damaged, truncated, not a backup, or written by a newer SQL Server version).",
        [
            "Verify the file was copied completely (compare size and SHA-256 with the catalog).",
            "A backup can only be restored on the same or a newer SQL Server version.",
        ]),
        [3203] = new(DiagnosisCategories.BackupMedia, "A read error occurred on the backup file.", ["The file is damaged or the storage failed; use another copy of the backup."]),
        [3183] = new(DiagnosisCategories.BackupMedia, "RESTORE detected an error (checksum failure) in the backup.", ["The backup is damaged; use another copy, and run RESTORE VERIFYONLY WITH CHECKSUM on other copies."]),
        [3187] = new(DiagnosisCategories.BackupMedia, "RESTORE WITH CHECKSUM was requested but the backup does not contain checksums.", ["Restore/verify without CHECKSUM, and enable CHECKSUM for future backups."]),
        [3266] = new(DiagnosisCategories.BackupMedia, "The backup data at the end of the file is incorrectly formatted (truncated or concurrent write).", ["Use another copy of the backup; check the storage for errors."]),
        [4208] = new(DiagnosisCategories.RecoveryModel, "BACKUP LOG is not allowed while the recovery model is SIMPLE.",
            ["Use full or differential backups for this database, or have the DBA switch it to FULL recovery (the Backup Center never changes recovery models)."]),
        [4214] = new(DiagnosisCategories.BackupChain, "BACKUP LOG cannot be performed because there is no current database backup.",
            ["Take a full (non copy-only) backup first to start the log chain."]),
        [3035] = new(DiagnosisCategories.BackupChain, "Cannot perform a differential backup because a current database (full) backup does not exist.",
            ["Take a full (non copy-only) backup first; copy-only full backups cannot serve as a differential base."]),
        [3041] = new(DiagnosisCategories.BackupDevice, "The backup failed to complete.", ["See the SQL Server error log for the underlying cause."]),
        [3117] = new(DiagnosisCategories.BackupChain, "The log or differential backup cannot be restored because no files are ready to roll forward.",
            ["Restore the full backup WITH NORECOVERY first, then the differential/log backups in order."]),
        [4305] = new(DiagnosisCategories.BackupChain, "The log backup is too recent to apply: there is a gap in the log chain.", ["Restore the missing log backups in LSN order."]),
        [4326] = new(DiagnosisCategories.BackupChain, "The log backup is too early to apply to the database.", ["Skip log backups already contained in the restored full/differential backup."]),
        [4330] = new(DiagnosisCategories.BackupChain, "The log backup cannot be applied (LSN mismatch).", ["Restore the backups in LSN order and check that they belong to the same chain."]),
        [3136] = new(DiagnosisCategories.BackupChain, "The differential backup cannot be restored because the database has not been restored to the correct earlier state.",
            ["Restore the matching full backup (its CheckpointLSN must equal the differential's DifferentialBaseLSN) WITH NORECOVERY first."]),
        [1801] = new(DiagnosisCategories.Restore, "The target database already exists.", ["Choose another target database name."]),
        [3154] = new(DiagnosisCategories.Restore, "The backup set holds a backup of a different database than the existing target.", ["Restore to a new database name."]),
        [3159] = new(DiagnosisCategories.Restore, "The tail of the log for the database has not been backed up.", ["Restore to a new database name; the Backup Center never overwrites a database without explicit approval."]),
        [1834] = new(DiagnosisCategories.Restore, "A database file cannot be overwritten because it is in use or exists.", ["Choose different data/log folders or file names."]),
        [3257] = new(DiagnosisCategories.DiskSpace, "There is insufficient free space on the disk for the restore.", ["Free disk space or restore to a different data/log folder."]),
        [112] = new(DiagnosisCategories.DiskSpace, "There is not enough space on the disk.", ["Free disk space on the backup target or choose another folder."]),
        [3202] = new(DiagnosisCategories.DiskSpace, "Write on the backup device failed (often: disk full or network interruption).", ["Check free space and network stability of the backup target."]),
        [911] = new(DiagnosisCategories.Database, "The database does not exist or cannot be accessed.", ["Check the database name and its state."]),
        [15151] = new(DiagnosisCategories.Configuration, "The backup encryption certificate does not exist or is not accessible.",
            ["Create the certificate in master (with a backup of the certificate and its private key!) or correct its name."]),
    };

    private static Rule PermissionRule(string message) => new(DiagnosisCategories.Permission, message,
    [
        "Backups require membership in sysadmin, or db_backupoperator / db_owner in each database (BACKUP DATABASE / BACKUP LOG permission).",
        "Restores require CREATE DATABASE (dbcreator) for new databases.",
        "Reading service information requires VIEW SERVER STATE; reading backup history requires access to msdb.",
    ]);

    /// <summary>Generic statement-terminating messages; a more specific error in the same batch wins.</summary>
    private static readonly HashSet<int> GenericNumbers = [3013, 3014, 3624];

    /// <summary>Classifies an exception without any network probing.</summary>
    public static DiagnosisResult Diagnose(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var detail = BuildTechnicalDetail(exception);

        switch (exception)
        {
            case OperationCanceledException:
                return Make(DiagnosisCategories.Cancelled, "The operation was cancelled.", [], detail);
            case SqlOperationRefusedException refused:
                return Make(DiagnosisCategories.Refused, refused.Message, [], detail);
            case SqlServerConfigurationException cfg:
                return Make(DiagnosisCategories.Configuration, cfg.Message, ["Edit the server registration and re-enter the missing values."], detail);
            case SqlGatewayException { Diagnosis: { } existing }:
                return existing;
        }

        var sql = Find<SqlException>(exception);
        var auth = Find<AuthenticationException>(exception);
        var allText = CollectMessages(exception);

        if (auth is not null || LooksLikeCertificateProblem(allText))
            return From(CertificateRule, detail);

        if (sql is not null)
        {
            Rule? best = null;
            foreach (SqlError e in sql.Errors)
            {
                if (GenericNumbers.Contains(e.Number)) continue;
                if (Rules.TryGetValue(e.Number, out var r)) { best = r; break; }
            }
            if (best is null && Rules.TryGetValue(sql.Number, out var top)) best = top;
            if (best is not null)
            {
                // A login timeout surfaces as -2; with "pre-login handshake" text it is usually TLS or a filtered port.
                return From(best, detail);
            }
        }

        var socket = Find<SocketException>(exception);
        if (socket is not null)
        {
            var r = FromSocket(socket.SocketErrorCode);
            if (r is not null) return From(r, detail);
        }

        var win32 = Find<Win32Exception>(exception);
        if (win32 is not null && Rules.TryGetValue(win32.NativeErrorCode, out var w)) return From(w, detail);

        if (Find<TimeoutException>(exception) is not null || allText.Contains("timeout", StringComparison.OrdinalIgnoreCase) && allText.Contains("expired", StringComparison.OrdinalIgnoreCase))
            return From(TimeoutRule, detail);
        if (allText.Contains("Login failed", StringComparison.OrdinalIgnoreCase))
            return From(Rules[18456], detail);
        if (allText.Contains("network-related or instance-specific", StringComparison.OrdinalIgnoreCase))
            return From(NetworkRule, detail);
        if (allText.Contains("Error Locating Server/Instance", StringComparison.OrdinalIgnoreCase))
            return From(InstanceRule, detail);

        return Make(DiagnosisCategories.Unknown, sql is not null ? FirstLine(SqlConnectionFactory.Redact(sql.Message)) : FirstLine(SqlConnectionFactory.Redact(exception.Message)),
            ["See the technical details; if the problem persists, check the SQL Server error log."], detail);
    }

    /// <summary>
    /// Classifies an exception and, for connectivity problems, pinpoints DNS vs. TCP by resolving the host
    /// and probing the TCP port (explicit port, or 1433 for a default instance).
    /// </summary>
    public static async Task<DiagnosisResult> DiagnoseAsync(Exception exception, SqlServerRegistration? server, CancellationToken ct = default)
    {
        var baseline = Diagnose(exception);
        if (server is null || !DiagnosisCategories.IsConnectivity(baseline.Category)) return baseline;

        try
        {
            return await ProbeAsync(baseline, server, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception probeError)
        {
            return Append(baseline, $"Probe failed: {probeError.GetType().Name}: {probeError.Message}");
        }
    }

    private static async Task<DiagnosisResult> ProbeAsync(DiagnosisResult baseline, SqlServerRegistration server, CancellationToken ct)
    {
        var host = string.IsNullOrWhiteSpace(server.IpAddress) ? server.ServerName?.Trim() : server.IpAddress!.Trim();
        if (string.IsNullOrWhiteSpace(host)) return baseline;
        if (host.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) host = host[4..];
        if (host is "." or "(local)" or "(localdb)") host = "localhost";

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            try
            {
                using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                dnsCts.CancelAfter(TimeSpan.FromSeconds(10));
                addresses = await Dns.GetHostAddressesAsync(host, dnsCts.Token).ConfigureAwait(false);
            }
            catch (SocketException se)
            {
                return Make(DiagnosisCategories.Dns, $"The host name '{host}' could not be resolved by DNS ({se.SocketErrorCode}).", DnsRule.Suggestions,
                    baseline.TechnicalDetail + $"\nProbe: DNS lookup of '{host}' failed: {se.SocketErrorCode}.");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return Make(DiagnosisCategories.Dns, $"DNS lookup of '{host}' timed out.", DnsRule.Suggestions,
                    baseline.TechnicalDetail + $"\nProbe: DNS lookup of '{host}' timed out.");
            }
            if (addresses.Length == 0)
                return Make(DiagnosisCategories.Dns, $"The host name '{host}' resolved to no addresses.", DnsRule.Suggestions, baseline.TechnicalDetail);
        }

        int? port = server.Port is > 0 ? server.Port : string.IsNullOrWhiteSpace(server.InstanceName) ? 1433 : null;
        var resolved = string.Join(", ", addresses.Select(a => a.ToString()));
        if (port is null)
        {
            return Append(baseline, $"Probe: '{host}' resolves to {resolved}. Named instance '{server.InstanceName}' without explicit port: the port is discovered via SQL Browser (UDP 1434), which cannot be probed reliably.");
        }

        var timeout = TimeSpan.FromSeconds(Math.Clamp(server.ConnectionTimeoutSeconds, 2, 10));
        var outcome = await ProbeTcpAsync(addresses, port.Value, timeout, ct).ConfigureAwait(false);
        var probeLine = $"Probe: '{host}' resolves to {resolved}; TCP port {port}: {outcome}.";
        return outcome switch
        {
            SocketError.Success => Append(baseline, probeLine + " The port is open, so the problem is in the SQL Server instance/protocol/TLS layer, not the network path."),
            SocketError.ConnectionRefused => Make(DiagnosisCategories.Network,
                $"Host '{host}' is reachable but nothing is listening on TCP port {port}.",
                [
                    "The SQL Server service may be stopped: start it in SQL Server Configuration Manager.",
                    $"Verify the port: the instance may listen on a different port than {port} (see the SQL Server error log: 'Server is listening on ...').",
                    "Verify that the TCP/IP protocol is enabled for the instance.",
                ], baseline.TechnicalDetail + "\n" + probeLine),
            SocketError.TimedOut => Make(DiagnosisCategories.Firewall,
                $"No answer from '{host}' on TCP port {port} within {timeout.TotalSeconds:0}s: a firewall is probably dropping the traffic, or the host is down.",
                [
                    $"Allow inbound TCP {port} in Windows Firewall on the SQL Server machine and in any network firewall between the machines.",
                    "Check that the host is up (ping may be blocked, so test with Test-NetConnection -ComputerName <host> -Port <port>).",
                    "Verify the port number.",
                ], baseline.TechnicalDetail + "\n" + probeLine),
            SocketError.HostUnreachable or SocketError.NetworkUnreachable => Make(DiagnosisCategories.Network,
                $"Host '{host}' is unreachable from the Backup Center ({outcome}).",
                ["Check routing/VPN between the Backup Center and the SQL Server.", "Verify the IP address."],
                baseline.TechnicalDetail + "\n" + probeLine),
            _ => Append(baseline, probeLine),
        };
    }

    internal static async Task<SocketError> ProbeTcpAsync(IPAddress[] addresses, int port, TimeSpan timeout, CancellationToken ct)
    {
        var last = SocketError.SocketError;
        foreach (var address in addresses.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).Take(3))
        {
            using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, port), cts.Token).ConfigureAwait(false);
                return SocketError.Success;
            }
            catch (SocketException se)
            {
                last = se.SocketErrorCode;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                last = SocketError.TimedOut;
            }
        }
        return last;
    }

    private static Rule? FromSocket(SocketError code) => code switch
    {
        SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => DnsRule,
        SocketError.ConnectionRefused or SocketError.ConnectionReset or SocketError.ConnectionAborted => RefusedRule,
        SocketError.TimedOut => TimeoutRule,
        SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.NetworkDown => NetworkRule,
        _ => null,
    };

    private static bool LooksLikeCertificateProblem(string text) =>
        text.Contains("certificate chain", StringComparison.OrdinalIgnoreCase)
        || text.Contains("not trusted", StringComparison.OrdinalIgnoreCase) && text.Contains("certificate", StringComparison.OrdinalIgnoreCase)
        || text.Contains("RemoteCertificateValidationCallback", StringComparison.OrdinalIgnoreCase)
        || text.Contains("certificate", StringComparison.OrdinalIgnoreCase) && text.Contains("name", StringComparison.OrdinalIgnoreCase) && text.Contains("match", StringComparison.OrdinalIgnoreCase);

    private static T? Find<T>(Exception? ex) where T : Exception
    {
        for (var depth = 0; ex is not null && depth < 16; depth++, ex = ex.InnerException)
        {
            if (ex is T t) return t;
            if (ex is AggregateException agg)
                foreach (var inner in agg.InnerExceptions)
                    if (Find<T>(inner) is { } found) return found;
        }
        return null;
    }

    private static string CollectMessages(Exception ex)
    {
        var sb = new StringBuilder();
        for (Exception? e = ex; e is not null; e = e.InnerException) sb.Append(e.Message).Append('\n');
        return sb.ToString();
    }

    internal static string BuildTechnicalDetail(Exception ex)
    {
        var sb = new StringBuilder();
        if (Find<SqlException>(ex) is { } sql)
        {
            foreach (SqlError e in sql.Errors)
                sb.Append("Msg ").Append(e.Number).Append(", Level ").Append(e.Class).Append(", State ").Append(e.State)
                  .Append(": ").Append(e.Message.Trim()).Append('\n');
        }
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            sb.Append(e.GetType().Name);
            if (e is SocketException se) sb.Append(" (").Append(se.SocketErrorCode).Append(')');
            else if (e is Win32Exception w) sb.Append(" (").Append(w.NativeErrorCode).Append(')');
            sb.Append(": ").Append(e.Message.Trim()).Append('\n');
        }
        return SqlConnectionFactory.Redact(sb.ToString().TrimEnd());
    }

    private static DiagnosisResult From(Rule r, string detail) => Make(r.Category, r.Message, r.Suggestions, detail);

    private static DiagnosisResult Make(string category, string message, IReadOnlyList<string> suggestions, string? detail) => new()
    {
        Category = category,
        Message = SqlConnectionFactory.Redact(message),
        Suggestions = suggestions,
        TechnicalDetail = detail,
    };

    private static DiagnosisResult Append(DiagnosisResult d, string line) => new()
    {
        Category = d.Category,
        Message = d.Message,
        Suggestions = d.Suggestions,
        TechnicalDetail = string.IsNullOrEmpty(d.TechnicalDetail) ? line : d.TechnicalDetail + "\n" + line,
    };

    private static string FirstLine(string s)
    {
        var i = s.IndexOfAny(['\r', '\n']);
        return i < 0 ? s : s[..i];
    }
}

/// <summary>Raised by the gateway for SQL Server failures; carries a ready-to-display diagnosis. The inner exception is the original error.</summary>
public sealed class SqlGatewayException : Exception
{
    public SqlGatewayException(string message, DiagnosisResult diagnosis, Exception inner) : base(message, inner)
    {
        Diagnosis = diagnosis;
    }

    public DiagnosisResult Diagnosis { get; }

    /// <summary>The primary SQL Server error number, when the failure came from SQL Server.</summary>
    public int? SqlErrorNumber => (InnerException as SqlException)?.Number;
}

/// <summary>A safety rule refused the operation before anything was executed on the server.</summary>
public sealed class SqlOperationRefusedException(string message) : InvalidOperationException(message);
