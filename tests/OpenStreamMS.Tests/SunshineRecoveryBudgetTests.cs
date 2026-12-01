using OpenStreamMS.Core.Helpers;

namespace OpenStreamMS.Tests;

public sealed class SunshineRecoveryBudgetTests
{
    [Fact]
    public void LimitsRepeatedCrashesAndAllowsRecoveryAfterWindow()
    {
        var budget = new SunshineRecoveryBudget();
        Assert.True(budget.TryRetry(100));
        Assert.True(budget.TryRetry(200));
        Assert.True(budget.TryRetry(300));
        Assert.False(budget.TryRetry(400));
        Assert.False(budget.TryRetry(100 + SunshineRecoveryBudget.WindowMilliseconds - 1));
        Assert.True(budget.TryRetry(100 + SunshineRecoveryBudget.WindowMilliseconds));
        Assert.False(budget.TryRetry(100 + SunshineRecoveryBudget.WindowMilliseconds));
    }

    [Fact]
    public void ExplicitNewSessionResetsTheBudget()
    {
        var budget = new SunshineRecoveryBudget();
        for (int i = 0; i < SunshineRecoveryBudget.MaxRetries; i++) Assert.True(budget.TryRetry(i));
        Assert.False(budget.TryRetry(4));
        budget.Reset();
        Assert.True(budget.TryRetry(5));
    }
}
