using NAudio.Wave;
using OpenStreamMS.Services.Seats;

namespace OpenStreamMS.Tests;

public sealed class SeatAudioRetirementTests
{
    [Fact]
    public void RetiredProviderReturnsSilenceAndRejectsLaterSamples()
    {
        var provider = new SeatJitterBuffer(new WaveFormat(8000, 16, 1));
        var samples = Enumerable.Repeat((byte)0x3f, 1600).ToArray();
        provider.Add(samples);
        var read = new byte[160];
        Assert.Equal(read.Length, provider.Read(read, 0, read.Length));
        Assert.Contains(read, value => value != 0);
        provider.Retire();
        provider.Add(samples);
        Array.Fill(read, (byte)0xff);
        Assert.Equal(read.Length, provider.Read(read, 0, read.Length));
        Assert.All(read, value => Assert.Equal((byte)0, value));
    }
}
