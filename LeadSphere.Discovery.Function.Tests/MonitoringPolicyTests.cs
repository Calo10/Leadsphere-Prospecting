using LeadSphere.Discovery.Function.Billing;
using Nexa.Billing.Client;
using Xunit;

namespace LeadSphere.Discovery.Function.Tests;

public class MonitoringPolicyTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 0, 0, 5, TimeSpan.Zero);

    [Fact]
    public void Resolve_MissingOrInvalid_IsWeekly_UnlimitedIsUnrestricted_EnterpriseDaily()
    {
        Assert.Equal(MonitoringPolicy.Weekly, MonitoringPolicy.Resolve(null));
        Assert.Equal(MonitoringPolicy.Weekly, MonitoringPolicy.Resolve(new FeatureEntitlement { Limit = 0 }));
        Assert.Equal(TimeSpan.FromDays(7), MonitoringPolicy.Resolve(new FeatureEntitlement { Limit = 7 }));
        Assert.Equal(TimeSpan.FromDays(1), MonitoringPolicy.Resolve(new FeatureEntitlement { Limit = 1 }));
        Assert.Null(MonitoringPolicy.Resolve(new FeatureEntitlement { Unlimited = true }));
    }

    [Fact]
    public void Weekly_FirstEvaluationAlwaysRuns_ThenOncePerWindow()
    {
        Assert.True(MonitoringPolicy.IsDue(null, MonitoringPolicy.Weekly, T0));               // baseline
        Assert.False(MonitoringPolicy.IsDue(T0, MonitoringPolicy.Weekly, T0.AddHours(12)));   // next timer tick
        Assert.False(MonitoringPolicy.IsDue(T0, MonitoringPolicy.Weekly, T0.AddDays(6)));     // manual renewal mid-week
        Assert.True(MonitoringPolicy.IsDue(T0, MonitoringPolicy.Weekly, T0.AddDays(7).AddSeconds(-5))); // timer tick a few seconds early
        Assert.True(MonitoringPolicy.IsDue(T0, null, T0.AddMinutes(1)));                      // Disabled / unrestricted
    }

    [Fact]
    public void Weekly_TwiceDailyTimer_RunsAtMostFiveTimesInA31DayMonth()
    {
        // Simulates the real timer (00:00 and 12:00 UTC) over 31 days; an evaluation updates the last-evaluated time.
        DateTimeOffset? last = null;
        var runs = 0;
        for (var t = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero); t < new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero); t = t.AddHours(12))
            if (MonitoringPolicy.IsDue(last, MonitoringPolicy.Weekly, t)) { runs++; last = t.AddSeconds(5); }
        Assert.Equal(5, runs);
    }
}
