using OpenStreamMS.Services.Sunshine;
using Xunit;

namespace OpenStreamMS.Tests;

public sealed class SunshineStateReadTests : IDisposable
{
    private readonly string _directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;

    [Fact]
    public void SnapshotRetainsOriginalText()
    {
        string path = Path.Combine(_directory, "state.json");
        const string text = "{\"root\":{\"named_devices\":[]}}";
        File.WriteAllText(path, text);
        Assert.Equal(text, SunshineManager.ReadBoundedText(path));
    }

    [Fact]
    public void OversizedStateIsRejected()
    {
        string path = Path.Combine(_directory, "state.json");
        using (var stream = File.Create(path)) stream.SetLength(SunshineManager.MaximumStateBytes + 1L);
        Assert.Throws<IOException>(() => SunshineManager.ReadBoundedText(path));
    }

    [Fact]
    public void EncoderLogReadsOnlyFromRequestedOffset()
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("old\nCreating encoder [h264_amf]"));
        stream.Position = 4;
        Assert.Equal("Creating encoder [h264_amf]", SunshineManager.ReadEncoderLogChunk(stream));
    }

    [Fact]
    public void OversizedEncoderLogIsNotRead()
    {
        using var stream = new MemoryStream(new byte[SunshineManager.MaximumEncoderLogBytes + 1]);
        Assert.Empty(SunshineManager.ReadEncoderLogChunk(stream));
        Assert.Equal(0L, stream.Position);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
