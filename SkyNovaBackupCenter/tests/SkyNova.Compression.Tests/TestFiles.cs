using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace SkyNova.Compression.Tests;

/// <summary>Per-test temporary directory plus data generators.</summary>
public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "skynova-ctest-" + Guid.NewGuid().ToString("N")[..10]);

    public TempDir() => Directory.CreateDirectory(Path);

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try { Directory.Delete(Path, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

public enum DataKind { Empty, Text, Random, Tiny }

public static class TestData
{
    /// <summary>Writes a deterministic test file of the given kind and size.</summary>
    public static string Create(string path, DataKind kind, int size = 5 * 1024 * 1024 + 123)
    {
        switch (kind)
        {
            case DataKind.Empty:
                System.IO.File.WriteAllBytes(path, []);
                break;
            case DataKind.Tiny:
                System.IO.File.WriteAllBytes(path, [42]);
                break;
            case DataKind.Random:
            {
                var bytes = new byte[size];
                RandomNumberGenerator.Fill(bytes);
                System.IO.File.WriteAllBytes(path, bytes);
                break;
            }
            case DataKind.Text:
            {
                var rnd = new Random(1234);
                using var w = new StreamWriter(path, false, new UTF8Encoding(false));
                long written = 0;
                var sb = new StringBuilder();
                while (written < size)
                {
                    sb.Clear();
                    sb.Append("INSERT INTO dbo.Orders(Id, Customer, Amount, Status) VALUES (")
                      .Append(rnd.Next(1, 10_000_000)).Append(", N'Customer ").Append(rnd.Next(1, 5000))
                      .Append("', ").Append(rnd.Next(1, 99999)).Append('.').Append(rnd.Next(0, 99))
                      .Append(", '").Append(rnd.Next(3) switch { 0 => "Pending", 1 => "Shipped", _ => "Cancelled" }).Append("');\n");
                    var line = sb.ToString();
                    w.Write(line);
                    written += line.Length;
                }
                break;
            }
        }
        return path;
    }

    public static string Sha256(string path)
    {
        using var fs = System.IO.File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    /// <summary>Runs an external tool and returns (exit code, stdout+stderr).</summary>
    public static (int ExitCode, string Output) Run(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        return (p.ExitCode, stdout.Result + stderr.Result);
    }

    public static string? FindOnPath(params string[] names)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var n in names)
            {
                var p = System.IO.Path.Combine(dir, n);
                if (System.IO.File.Exists(p)) return p;
            }
        return null;
    }
}

/// <summary>Synchronous IProgress (System.Progress posts asynchronously, which makes tests racy).</summary>
public sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}
