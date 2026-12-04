using SkyNova.Core.Model;

namespace SkyNova.Core.Tests;

public class RetryPolicyTests
{
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(4, 8)]
    [InlineData(5, 16)]
    [InlineData(6, 30)]   // capped at MaxDelay
    [InlineData(50, 30)]
    public void Default_policy_doubles_and_caps(int attempt, double expectedMinutes)
        => Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), new RetryPolicy().DelayForAttempt(attempt));

    [Fact]
    public void Custom_factor_and_cap()
    {
        var p = new RetryPolicy { InitialDelay = TimeSpan.FromSeconds(10), BackoffFactor = 3, MaxDelay = TimeSpan.FromSeconds(100) };
        Assert.Equal(TimeSpan.FromSeconds(10), p.DelayForAttempt(1));
        Assert.Equal(TimeSpan.FromSeconds(30), p.DelayForAttempt(2));
        Assert.Equal(TimeSpan.FromSeconds(90), p.DelayForAttempt(3));
        Assert.Equal(TimeSpan.FromSeconds(100), p.DelayForAttempt(4));
    }

    [Fact]
    public void Huge_attempt_numbers_do_not_overflow()
        => Assert.Equal(TimeSpan.FromMinutes(30), new RetryPolicy().DelayForAttempt(int.MaxValue));
}
