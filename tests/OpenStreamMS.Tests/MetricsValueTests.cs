using OpenStreamMS.Services.Metrics;

namespace OpenStreamMS.Tests;

public class MetricsValueTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(25.24, 25.2)]
    [InlineData(100, 100)]
    [InlineData(112, 100)]
    public void Finite_utilization_is_rounded_and_capped(double value, double expected) =>
        Assert.Equal((double?)expected, SystemMetrics.NormalizeUtilization(value));

    [Theory]
    [InlineData(-0.01)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Invalid_utilization_is_unavailable(double value) =>
        Assert.Null(SystemMetrics.NormalizeUtilization(value));

    [Fact]
    public void Missing_utilization_remains_unavailable() =>
        Assert.Null(SystemMetrics.NormalizeUtilization(null));

    [Fact]
    public void Memory_does_not_underflow_when_available_exceeds_total()
    {
        const ulong gib = 1024UL * 1024 * 1024;
        Assert.Equal((0d, 0d), SystemMetrics.NormalizeMemory(4 * gib, 5 * gib));
        Assert.Equal((0d, 0d), SystemMetrics.NormalizeMemory(0, 0));
        Assert.Equal((3d, 4d), SystemMetrics.NormalizeMemory(4 * gib, gib));
        Assert.Equal((0d, 4d), SystemMetrics.NormalizeMemory(4 * gib, 4 * gib));
        Assert.Equal((4d, 4d), SystemMetrics.NormalizeMemory(4 * gib, 0));
    }
}
