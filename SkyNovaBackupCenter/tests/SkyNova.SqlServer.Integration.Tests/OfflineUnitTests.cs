using System.Net.Sockets;
using SkyNova.Core.Model;
using SkyNova.SqlServer.Internal;

namespace SkyNova.SqlServer.Integration.Tests;

/// <summary>Pure unit tests; they do not need a SQL Server.</summary>
public sealed class OfflineUnitTests
{
    [Theory]
    [InlineData("16.0.4325.4", 3, "Developer Edition (64-bit)", true, true)]
    [InlineData("16.0.1000.6", 2, "Standard Edition (64-bit)", true, true)]
    [InlineData("15.0.2000.5", 4, "Express Edition (64-bit)", false, false)]
    [InlineData("13.0.4001.0", 2, "Web Edition (64-bit)", false, false)]
    [InlineData("12.0.2000.8", 2, "Standard Edition (64-bit)", true, true)]
    [InlineData("11.0.7001.0", 2, "Standard Edition (64-bit)", true, false)]
    [InlineData("10.50.6000.34", 2, "Standard Edition (64-bit)", true, false)]
    [InlineData("10.0.6000.29", 2, "Standard Edition (64-bit)", false, false)]
    [InlineData("10.0.6000.29", 3, "Enterprise Edition (64-bit)", true, false)]
    [InlineData("12.0.2000.8", 5, "SQL Azure", false, false)]
    public void Capabilities_by_version_and_edition(string version, int engineEdition, string edition, bool compression, bool encryption)
    {
        var v = SqlServerVersion.Parse(version);
        Assert.Equal(compression, SqlServerCapabilities.SupportsNativeCompression(v, engineEdition, edition));
        Assert.Equal(encryption, SqlServerCapabilities.SupportsBackupEncryption(v, engineEdition, edition));
    }

    [Fact]
    public void Version_parsing_and_names()
    {
        var v = SqlServerVersion.Parse("10.50.6000.34");
        Assert.Equal((10, 50, 6000), (v.Major, v.Minor, v.Build));
        Assert.Equal("SQL Server 2008 R2", SqlServerCapabilities.ProductName(v));
        Assert.Equal("SQL Server 2022", SqlServerCapabilities.ProductName(SqlServerVersion.Parse("16.0.1")));
        Assert.Equal(default, SqlServerVersion.Parse(null));
        Assert.True(SqlServerCapabilities.HasDefaultBackupPathProperty(SqlServerVersion.Parse("15.0")));
        Assert.False(SqlServerCapabilities.HasDefaultBackupPathProperty(SqlServerVersion.Parse("14.0")));
    }

    [Theory]
    [InlineData(3211, "10 percent processed.", 10.0)]
    [InlineData(3211, "100 percent processed.", 100.0)]
    [InlineData(3211, "45 Prozent verarbeitet.", 45.0)]
    [InlineData(4035, "Processed 344 pages for database 'x', file 'x' on file 1.", null)]
    [InlineData(3014, "BACKUP DATABASE successfully processed 346 pages in 0.034 seconds (79.388 MB/sec).", null)]
    public void Progress_messages_are_parsed(int number, string message, double? expected)
    {
        Assert.Equal(expected, SqlProgressParser.TryParse(number, message));
    }

    [Fact]
    public void Connection_strings_are_redacted()
    {
        var s = SqlConnectionFactory.Redact("Data Source=x;User ID=sa;Password=Secr3t!;Encrypt=True;PWD = \"a;b\"");
        Assert.DoesNotContain("Secr3t", s);
        Assert.DoesNotContain("a;b", s);
        Assert.Contains("Encrypt=True", s);
    }

    [Fact]
    public void Connection_builder_maps_registration()
    {
        var f = new SqlConnectionFactory(new InMemorySecretStore());
        var reg = new SqlServerRegistration
        {
            ServerName = "sql01", InstanceName = "PROD", AuthMode = SqlAuthMode.SqlServer, Username = "backup",
            Encrypt = SqlEncryptMode.Strict, TrustServerCertificate = true, HostNameInCertificate = "sql01.corp", ConnectionTimeoutSeconds = 7,
        };
        var b = f.Build(reg, "pw");
        Assert.Equal(@"sql01\PROD", b.DataSource);
        Assert.Equal(Microsoft.Data.SqlClient.SqlConnectionEncryptOption.Strict, b.Encrypt);
        Assert.False(b.TrustServerCertificate); // never with Strict
        Assert.Equal("sql01.corp", b.HostNameInCertificate);
        Assert.Equal(7, b.ConnectTimeout);
        Assert.Equal(SqlConnectionFactory.ApplicationName, b.ApplicationName);
        Assert.False(b.MultiSubnetFailover);
        Assert.False(b.IntegratedSecurity);

        reg.AuthMode = SqlAuthMode.Windows;
        reg.Port = 1500;
        reg.Encrypt = SqlEncryptMode.Optional;
        var w = f.Build(reg, "ignored");
        Assert.True(w.IntegratedSecurity);
        Assert.Equal("", w.Password);
        Assert.Equal("tcp:sql01,1500", w.DataSource);
        Assert.Equal(Microsoft.Data.SqlClient.SqlConnectionEncryptOption.Optional, w.Encrypt);
    }

    [Theory]
    [InlineData(@"D:\SQLData\", "x.mdf", @"D:\SQLData\x.mdf")]
    [InlineData(@"D:\SQLData", "x.mdf", @"D:\SQLData\x.mdf")]
    [InlineData(@"\\nas\stage", "x.mdf", @"\\nas\stage\x.mdf")]
    [InlineData("/var/opt/mssql/data/", "x.mdf", "/var/opt/mssql/data/x.mdf")]
    [InlineData("/", "x.mdf", "/x.mdf")]
    public void Server_paths_use_the_folder_separator(string folder, string file, string expected)
    {
        Assert.Equal(expected, SqlNames.CombineServerPath(folder, file));
    }

    [Fact]
    public void Restore_file_plan_derives_unique_target_names()
    {
        var files = new List<BackupFileEntry>
        {
            new() { LogicalName = "Sales", Type = "D" },
            new() { LogicalName = "Sales_2", Type = "D" },
            new() { LogicalName = "Sales:2", Type = "D" },
            new() { LogicalName = "Sales_log", Type = "L" },
        };
        var plan = RestoreFilePlanner.Plan("SkyNovaRT_x", files, [], @"E:\Data", "/logs");
        Assert.Equal(@"E:\Data\SkyNovaRT_x_Sales.mdf", plan[0].PhysicalName);
        Assert.Equal(@"E:\Data\SkyNovaRT_x_Sales_2.ndf", plan[1].PhysicalName);
        Assert.Equal(@"E:\Data\SkyNovaRT_x_Sales_2_2.ndf", plan[2].PhysicalName);
        Assert.Equal("/logs/SkyNovaRT_x_Sales_log.ldf", plan[3].PhysicalName);

        var overridden = RestoreFilePlanner.Plan("T", files.Take(1).ToList(), [new() { LogicalName = "sales", PhysicalName = @"F:\x.mdf" }], @"E:\Data", @"E:\Log");
        Assert.Equal(@"F:\x.mdf", overridden[0].PhysicalName);
    }

    [Fact]
    public void Generated_backup_statement_uses_parameters_and_never_init_or_format()
    {
        var sql = SqlStatements.Backup(log: false, differential: true, copyOnly: false, compression: true, checksum: true,
            encryptionAlgorithm: "AES_256", quotedCertificate: SqlNames.QuoteName("Cert]X"), maxTransferSize: true);
        Assert.Equal("BACKUP DATABASE @db TO DISK = @path WITH DIFFERENTIAL, COMPRESSION, CHECKSUM, ENCRYPTION (ALGORITHM = AES_256, SERVER CERTIFICATE = [Cert]]X]), MAXTRANSFERSIZE = @maxTransferSize, NOINIT, NOFORMAT, NAME = @name, DESCRIPTION = @description, STATS = 1;", sql);
        Assert.DoesNotContain(" INIT", sql);
        Assert.DoesNotContain(" FORMAT", sql);

        var express = SqlStatements.Backup(log: true, differential: false, copyOnly: true, compression: null, checksum: false, null, null, false);
        Assert.Equal("BACKUP LOG @db TO DISK = @path WITH COPY_ONLY, NO_CHECKSUM, NOINIT, NOFORMAT, NAME = @name, DESCRIPTION = @description, STATS = 1;", express);

        var restore = SqlStatements.Restore(log: false, moveCount: 2, replace: false, checksum: true, stopAt: false, recovery: false);
        Assert.Equal("RESTORE DATABASE @db FROM DISK = @path WITH MOVE @l0 TO @p0, MOVE @l1 TO @p1, CHECKSUM, NORECOVERY, STATS = 5;", restore);
    }

    [Theory]
    [InlineData(SocketError.ConnectionRefused, DiagnosisCategories.Network)]
    [InlineData(SocketError.HostNotFound, DiagnosisCategories.Dns)]
    [InlineData(SocketError.TimedOut, DiagnosisCategories.Timeout)]
    public void Socket_errors_are_classified(SocketError error, string category)
    {
        var ex = new InvalidOperationException("wrapper", new SocketException((int)error));
        Assert.Equal(category, SqlErrorDiagnoser.Diagnose(ex).Category);
    }

    [Fact]
    public void Certificate_errors_are_classified()
    {
        var ex = new Exception("A connection was successfully established with the server, but then an error occurred during the login process. (provider: SSL Provider, error: 0 - The certificate chain was issued by an authority that is not trusted.)");
        var d = SqlErrorDiagnoser.Diagnose(ex);
        Assert.Equal(DiagnosisCategories.Certificate, d.Category);
        Assert.Contains(d.Suggestions, s => s.Contains("Trust server certificate"));
    }

    [Fact]
    public void Diagnosis_never_contains_passwords()
    {
        var d = SqlErrorDiagnoser.Diagnose(new Exception("Failed: Server=x;Password=TopSecret;"));
        Assert.DoesNotContain("TopSecret", d.Message + d.TechnicalDetail);
    }
}
