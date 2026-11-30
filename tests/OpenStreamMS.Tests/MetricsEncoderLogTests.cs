using System.Text;
using OpenStreamMS.Services.Metrics;

namespace OpenStreamMS.Tests;

public class MetricsEncoderLogTests
{
    [Fact]
    public void Empty_and_short_logs_are_read_without_padding()
    {
        using var empty = new MemoryStream();
        Assert.Empty(SystemMetrics.ReadEncoderLogTail(empty));
        using var shortLog = new MemoryStream(Encoding.UTF8.GetBytes("encoder sample\n"));
        Assert.Equal("encoder sample\n", SystemMetrics.ReadEncoderLogTail(shortLog));
    }

    [Fact]
    public void Large_log_reads_only_the_final_bounded_window()
    {
        int limit = SystemMetrics.EncoderLogTailBytes;
        using var log = new MemoryStream(Encoding.UTF8.GetBytes("discard" + new string('a', limit)));
        Assert.Equal(new string('a', limit), SystemMetrics.ReadEncoderLogTail(log));
        Assert.Equal(log.Length, log.Position);
    }

    [Fact]
    public void Concurrent_append_does_not_expand_the_captured_window()
    {
        int limit = SystemMetrics.EncoderLogTailBytes;
        using var log = new ChangingLog(new string('a', limit), stream =>
        {
            stream.Position = stream.Length;
            stream.Write(Encoding.UTF8.GetBytes(new string('b', limit)));
        });
        Assert.Equal(new string('a', limit), SystemMetrics.ReadEncoderLogTail(log));
        Assert.Equal(2L * limit, log.Length);
        Assert.Equal((long)limit, log.Position);
    }

    [Fact]
    public void Concurrent_truncation_returns_only_bytes_actually_read()
    {
        using var log = new ChangingLog("first second", stream => stream.SetLength(5));
        Assert.Equal("first", SystemMetrics.ReadEncoderLogTail(log));
    }

    [Fact]
    public void Byte_order_mark_is_decoded_as_before()
    {
        var encoding = Encoding.Unicode;
        using var log = new MemoryStream(encoding.GetPreamble().Concat(encoding.GetBytes("sample")).ToArray());
        Assert.Equal("sample", SystemMetrics.ReadEncoderLogTail(log));
    }

    // In-memory fixture changes the content after the reader captures its length.
    private sealed class ChangingLog : MemoryStream
    {
        private Action<MemoryStream>? _change;

        public ChangingLog(string initial, Action<MemoryStream> change)
        {
            Write(Encoding.UTF8.GetBytes(initial));
            Position = 0;
            _change = change;
        }

        public override long Seek(long offset, SeekOrigin loc)
        {
            long position = base.Seek(offset, loc);
            var change = _change;
            _change = null;
            change?.Invoke(this);
            Position = position;
            return position;
        }
    }
}
