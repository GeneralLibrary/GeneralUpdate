using GeneralUpdate.Core.Hubs;
using GeneralUpdate.Core.Silent;
using GeneralUpdate.Core.Utilities;
using Microsoft.AspNetCore.SignalR.Client;

namespace CoreTest;

/// <summary>
/// Batch-5 fixes: 4-part version comparison, SignalR reconnect jitter floor,
/// and the silent-poll interval floor.
/// </summary>
public class ProtocolAndVersionFixTests
{
    // ── Semver: 4th (revision) segment participates in ordering ──

    [Fact]
    public void Semver_FourPartRevision_DistinguishesVersions()
    {
        Assert.True(Semver.TryParse("1.0.0.5", out var five));
        Assert.True(Semver.TryParse("1.0.0.0", out var zero));
        Assert.True(five > zero, "1.0.0.5 must be greater than 1.0.0.0 (revision preserved)");
        Assert.Equal("1.0.0.5", five.ToString());

        // Pure SemVer versions keep revision 0.
        Assert.True(Semver.TryParse("1.0.0", out var plain));
        Assert.Equal(zero, plain); // "1.0.0.0" normalizes to "1.0.0"
        Assert.True(five > plain);
    }

    [Fact]
    public void Semver_RevisionAffectsEqualityAndHash()
    {
        Assert.True(Semver.TryParse("2.3.4.1", out var a));
        Assert.True(Semver.TryParse("2.3.4.2", out var b));
        Assert.NotEqual(a, b);
        Assert.NotEqual(a.GetHashCode(), b.GetHashCode());
    }

    // ── SignalR reconnect jitter has a positive floor ──

    [Fact]
    public void RandomRetryPolicy_DelayNeverBelowOneSecond()
    {
        var policy = new RandomRetryPolicy();
        var context = new RetryContext
        {
            ElapsedTime = TimeSpan.Zero,
            PreviousRetryCount = 0,
            RetryReason = null!
        };
        for (var i = 0; i < 200; i++)
        {
            var delay = policy.NextRetryDelay(context);
            Assert.NotNull(delay);
            Assert.True(delay!.Value >= TimeSpan.FromSeconds(1), $"got {delay.Value}");
            Assert.True(delay.Value <= TimeSpan.FromSeconds(10.5));
        }
    }

    // ── Silent poll interval is clamped to a sane floor ──

    [Fact]
    public void SilentOrchestrator_MinimumPollInterval_IsPositive()
    {
        Assert.True(SilentPollOrchestrator.MinimumPollInterval >= TimeSpan.FromSeconds(1));
    }
}
