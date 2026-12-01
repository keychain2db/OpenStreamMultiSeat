using OpenStreamMS.Services.Seats;

namespace OpenStreamMS.Tests;

public sealed class HidInputBoundsTests
{
    [Theory]
    [InlineData("FE03AA01")]
    [InlineData("77FFFFFFFF")]
    [InlineData("97FFFFFFFF")]
    [InlineData("8500")]
    [InlineData("B4")]
    [InlineData("750195008102")]
    [InlineData("752195018102")]
    [InlineData("751095FF8102751095FF8102751095FF8102751095FF8102751095FF8102751095FF8102751095FF8102751095FF8102751095FF8102")]
    public void MalformedDescriptorsAreRejected(string hex) =>
        Assert.Throws<InvalidDataException>(() => HidReportLayout.Parse(Convert.FromHexString(hex)));

    [Fact]
    public void BootReportsAndBitReadsAreBounded()
    {
        var keyboard = HidReportLayout.Boot(1)!;
        Assert.True(keyboard.IsCompleteReport(0, 8));
        Assert.False(keyboard.IsCompleteReport(0, 7));
        Assert.False(keyboard.IsCompleteReport(1, 8));
        Assert.Equal(-1, HidReportLayout.Read([0xff], 0, 8, true));
        Assert.Throws<InvalidDataException>(() => HidReportLayout.Read([0xff], -1, 1, false));
        Assert.Throws<InvalidDataException>(() => HidReportLayout.Read([0xff], 1, 8, false));
        Assert.Throws<InvalidDataException>(() => HidReportLayout.Read([0xff], 0, 33, false));
    }

    [Fact]
    public void TruncatedInputDoesNotEmitEvents()
    {
        var events = new List<SeatInputEvent>();
        var translator = new HidTranslator(HidReportLayout.Boot(1)!, events.Add);
        translator.OnReport([0, 0, 4, 0, 0, 0, 0, 0]);
        Assert.Single(events);
        translator.OnReport([0, 0]);
        Assert.Single(events);
        translator.OnReport([0, 0, 0, 0, 0, 0, 0, 0]);
        Assert.Equal(2, events.Count);
    }

    [Fact]
    public void SameUsagePageInDifferentReportsDoesNotReleaseOtherKeys()
    {
        var layout = HidReportLayout.Parse(Convert.FromHexString("05071500250175019501850109048102850209058102"));
        var events = new List<SeatInputEvent>();
        var translator = new HidTranslator(layout, events.Add);
        translator.OnReport([1, 1]); // A down
        translator.OnReport([2, 1]); // B down, A stays held
        translator.OnReport([1, 0]); // A up, B stays held
        translator.OnReport([2]);    // truncated, B stays held
        translator.ReleaseAll();
        translator.ReleaseAll();
        Assert.Equal(new[] { (0x1E, 0), (0x30, 0), (0x1E, 1), (0x30, 1) },
            events.Select(e => ((int)e.Code, (int)e.Flags)).ToArray());
    }

    [Theory]
    [InlineData("05071500250175019501850109048102850209048102", 0x1E)]
    [InlineData("05071500250175019501850109318102850209328102", 0x2B)]
    public void SharedScancodeRemainsDownUntilEveryReportReleasesIt(string descriptor, int code)
    {
        var events = new List<SeatInputEvent>();
        var translator = new HidTranslator(HidReportLayout.Parse(Convert.FromHexString(descriptor)), events.Add);
        translator.OnReport([1, 1]);
        translator.OnReport([2, 1]);
        translator.OnReport([1, 0]);
        Assert.Single(events);
        translator.OnReport([2, 0]);
        Assert.Equal(new[] { (code, 0), (code, 1) }, events.Select(e => ((int)e.Code, (int)e.Flags)).ToArray());
    }

    [Fact]
    public void SharedMouseButtonUsesUnionOfReportStates()
    {
        var events = new List<SeatInputEvent>();
        var translator = new HidTranslator(HidReportLayout.Parse(Convert.FromHexString("05091500250175019501850109018102850209018102")), events.Add);
        translator.OnReport([1, 1]);
        translator.OnReport([2, 1]);
        translator.OnReport([1, 0]);
        Assert.Single(events);
        translator.ReleaseAll();
        translator.OnReport([2, 1]);
        translator.OnReport([2, 0]);
        Assert.Equal(new[] { 1, 2, 1, 2 }, events.Select(e => (int)e.Flags).ToArray());
    }

    [Fact]
    public void RolloverDoesNotReleasePreviousKeys()
    {
        var events = new List<SeatInputEvent>();
        var translator = new HidTranslator(HidReportLayout.Boot(1)!, events.Add);
        translator.OnReport([0, 0, 4, 0, 0, 0, 0, 0]);
        translator.OnReport([0, 0, 1, 1, 1, 1, 1, 1]);
        Assert.Single(events);
        translator.ReleaseAll();
        Assert.Equal(2, events.Count);
    }

    [Fact]
    public void ConfigurationDescriptorDoesNotReadIntoTheNextItem()
    {
        byte[] valid = [9, 4, 2, 0, 1, 3, 1, 1, 0, 9, 0x21, 0x11, 1, 0, 1, 0x22, 0x34, 0x12];
        Assert.Equal(0x1234, UsbHidReader.FindReportDescriptorLength(valid, 2));
        Assert.Equal(0, UsbHidReader.FindReportDescriptorLength(valid.AsSpan(0, 17), 2));
        valid[9] = 6; // header claims no space for its report descriptor entry
        Assert.Equal(0, UsbHidReader.FindReportDescriptorLength(valid, 2));
    }
}
