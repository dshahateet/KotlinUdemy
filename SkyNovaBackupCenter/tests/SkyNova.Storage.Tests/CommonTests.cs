using System.Net;
using System.Text;

namespace SkyNova.Storage.Tests;

public sealed class QuickXorHashTests
{
    // Vectors computed with an independent bit-rotation implementation (Python, 160-bit integer rotate-left by 11*i,
    // then XOR of the little-endian length into the last 8 bytes) and cross-checked against this port.
    [Theory]
    [InlineData("", "AAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("a", "YQAAAAAAAAAAAAAAAQAAAAAAAAA=")]
    [InlineData("abc", "YRDDGAAAAAAAAAAAAwAAAAAAAAA=")]
    [InlineData("The quick brown fox jumps over the lazy dog", "bMSlbysmxJL6S75XwfMcQZOpcr4=")]
    public void KnownVectors(string input, string expected)
        => Assert.Equal(expected, QuickXorHash.HashToBase64(Encoding.ASCII.GetBytes(input)));

    [Fact]
    public void LongerInputs()
    {
        var seq1000 = Enumerable.Range(0, 1000).Select(i => (byte)(i % 256)).ToArray();
        Assert.Equal("eMTc7ksneLHFfWI8T9W9y23sExM=", QuickXorHash.HashToBase64(seq1000));
        var seq100k = Enumerable.Range(0, 100000).Select(i => (byte)((i * 31 + 7) % 256)).ToArray();
        Assert.Equal("GD+KGCbnJ+lXCrS07JNiSpWmgvs=", QuickXorHash.HashToBase64(seq100k));
    }

    [Fact]
    public void IncrementalEqualsOneShot()
    {
        var data = TestData.Bytes(1_000_003, seed: 5);
        var expected = QuickXorHash.HashToBase64(data);
        var rnd = new Random(7);
        using var h = new QuickXorHash();
        var pos = 0;
        while (pos < data.Length)
        {
            var n = Math.Min(rnd.Next(1, 700), data.Length - pos);
            h.Append(data.AsSpan(pos, n));
            pos += n;
        }
        Assert.Equal(expected, Convert.ToBase64String(h.GetCurrentHash()));
        // HashAlgorithm API path gives the same result.
        using var h2 = new QuickXorHash();
        Assert.Equal(expected, Convert.ToBase64String(h2.ComputeHash(data)));
    }

    [Fact]
    public void MultiHasher_SkipsResentBytes()
    {
        var data = TestData.Bytes(10_000);
        using var m = new MultiHasher(HashKinds.Sha256 | HashKinds.Md5 | HashKinds.QuickXor);
        m.AppendAt(0, data.AsSpan(0, 6000));
        m.AppendAt(4000, data.AsSpan(4000, 6000)); // overlapping re-send
        Assert.Throws<InvalidOperationException>(() => m.AppendAt(20_000, data.AsSpan(0, 1)));
        var r = m.GetResults();
        Assert.Equal(TestData.Sha256(data), r.Sha256Hex);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(data)), r.Md5Hex);
        Assert.Equal(QuickXorHash.HashToBase64(data), r.QuickXorBase64);
    }
}

public sealed class RemotePathTests
{
    [Fact]
    public void SplitsAndJoins()
    {
        var s = RemotePath.SplitRelativeFolder("a/b\\c/");
        Assert.Equal(["a", "b", "c"], s);
        Assert.Equal("a/b/c/x.bak", RemotePath.Join(s, "x.bak"));
        Assert.Empty(RemotePath.SplitRelativeFolder(null));
        Assert.Empty(RemotePath.SplitRelativeFolder(""));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("a/..")]
    [InlineData("/a")]
    [InlineData("C:")]
    [InlineData("a/b*")]
    [InlineData("a/trailingdot.")]
    [InlineData("lpt1.txt")]
    public void RejectsUnsafeFolders(string folder) => Assert.ThrowsAny<ArgumentException>(() => RemotePath.SplitRelativeFolder(folder));
}

public sealed class TransferRetryTests
{
    [Fact]
    public void Delay_GrowsExponentially_WithJitter_AndCap()
    {
        var p = new RetryPolicy { BaseDelay = TimeSpan.FromSeconds(1), MaxDelay = TimeSpan.FromSeconds(10) };
        for (var i = 0; i < 50; i++)
        {
            Assert.InRange(TransferRetry.GetDelay(p, 1).TotalSeconds, 0.5, 1.0);
            Assert.InRange(TransferRetry.GetDelay(p, 3).TotalSeconds, 2.0, 4.0);
            Assert.InRange(TransferRetry.GetDelay(p, 20).TotalSeconds, 5.0, 10.0);
        }
    }

    [Fact]
    public void RetryAfter_IsHonored_AndCapped()
    {
        var p = new RetryPolicy { BaseDelay = TimeSpan.FromMilliseconds(10), MaxRetryAfter = TimeSpan.FromSeconds(30) };
        Assert.Equal(TimeSpan.FromSeconds(7), TransferRetry.GetDelay(p, 1, TimeSpan.FromSeconds(7)));
        Assert.Equal(TimeSpan.FromSeconds(30), TransferRetry.GetDelay(p, 1, TimeSpan.FromHours(1)));

        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.TryAddWithoutValidation("Retry-After", "12");
        Assert.Equal(TimeSpan.FromSeconds(12), TransferRetry.GetRetryAfter(response));
    }

    [Fact]
    public async Task Execute_RetriesTransientFailures()
    {
        var calls = 0;
        var result = await TransferRetry.ExecuteAsync(_ =>
        {
            calls++;
            if (calls < 3) throw new HttpRequestException("boom");
            return Task.FromResult(42);
        }, TestData.FastRetry, TestContext.Current.CancellationToken);
        Assert.Equal(42, result);
        Assert.Equal(3, calls);
    }
}
