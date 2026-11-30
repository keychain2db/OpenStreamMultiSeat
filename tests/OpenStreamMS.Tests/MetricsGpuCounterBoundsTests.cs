using OpenStreamMS.Services.Metrics;

namespace OpenStreamMS.Tests;

public class MetricsGpuCounterBoundsTests
{
    // A synthetic item size: these tests exercise byte/count arithmetic, not
    // the platform-specific native structure layout or PDH implementation.
    private const int ItemSize = 24;

    [Fact]
    public void Allocation_is_bounded()
    {
        uint limit = SystemMetrics.MaxGpuCounterBufferBytes;
        Assert.False(SystemMetrics.IsGpuCounterBufferSizeValid(0, ItemSize));
        Assert.False(SystemMetrics.IsGpuCounterBufferSizeValid(ItemSize - 1, ItemSize));
        Assert.True(SystemMetrics.IsGpuCounterBufferSizeValid(ItemSize, ItemSize));
        Assert.True(SystemMetrics.IsGpuCounterBufferSizeValid(limit, ItemSize));
        Assert.False(SystemMetrics.IsGpuCounterBufferSizeValid(limit + 1, ItemSize));
        Assert.False(SystemMetrics.IsGpuCounterBufferSizeValid(uint.MaxValue, ItemSize));
    }

    [Fact]
    public void Complete_arrays_and_empty_results_are_accepted()
    {
        Assert.True(SystemMetrics.IsGpuCounterArrayValid(96, 96, 4, ItemSize));
        Assert.True(SystemMetrics.IsGpuCounterArrayValid(96, 72, 2, ItemSize));
        Assert.True(SystemMetrics.IsGpuCounterArrayValid(96, 0, 0, ItemSize));
    }

    [Fact]
    public void Returned_bytes_cannot_exceed_the_original_allocation()
    {
        Assert.False(SystemMetrics.IsGpuCounterArrayValid(96, 97, 1, ItemSize));
        Assert.False(SystemMetrics.IsGpuCounterArrayValid(96, uint.MaxValue, 1, ItemSize));
    }

    [Fact]
    public void Item_count_must_fit_the_returned_bytes_without_overflow()
    {
        Assert.False(SystemMetrics.IsGpuCounterArrayValid(96, 71, 3, ItemSize));
        Assert.False(SystemMetrics.IsGpuCounterArrayValid(96, 0, 1, ItemSize));
        Assert.False(SystemMetrics.IsGpuCounterArrayValid(96, 96, uint.MaxValue, ItemSize));
    }

    [Fact]
    public void Invalid_item_size_or_allocation_is_rejected()
    {
        Assert.False(SystemMetrics.IsGpuCounterArrayValid(96, 96, 1, 0));
        Assert.False(SystemMetrics.IsGpuCounterArrayValid(96, 96, 1, -1));
        Assert.False(SystemMetrics.IsGpuCounterArrayValid(uint.MaxValue, 96, 1, ItemSize));
    }
}
