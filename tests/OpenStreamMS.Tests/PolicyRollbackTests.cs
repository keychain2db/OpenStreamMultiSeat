using OpenStreamMS.Core.Helpers;
using OpenStreamMS.Services.Gamepad;
using OpenStreamMS.Services.Seats;
using Xunit;

namespace OpenStreamMS.Tests;

public sealed class PolicyRollbackTests
{
    [Fact]
    public void SameUserPolicyAcceptsOnlyRecordedOriginalValues()
    {
        Assert.Equal(-1, SingleSessionPerUser.DecodeOriginal("1:missing"));
        Assert.Equal(1, SingleSessionPerUser.DecodeOriginal("1:enabled"));
        Assert.Throws<InvalidOperationException>(() => SingleSessionPerUser.DecodeOriginal("0"));
        Assert.Throws<InvalidOperationException>(() => SingleSessionPerUser.DecodeOriginal("1:disabled"));
    }

    [Fact]
    public void SteamFilterRecordRequiresTheFilterBeingRemoved()
    {
        Assert.Equal(new[] { "HidHide", "steamxbox" }, SteamXboxFilter.DecodeOriginal("[\"HidHide\",\"steamxbox\"]"));
        Assert.Throws<InvalidOperationException>(() => SteamXboxFilter.DecodeOriginal("[\"HidHide\"]"));
        Assert.Throws<InvalidOperationException>(() => SteamXboxFilter.DecodeOriginal("[\"steamxbox\",null]"));
        Assert.Throws<InvalidOperationException>(() => SteamXboxFilter.DecodeOriginal("[\"steamxbox\",\"\"]"));
    }

    [Theory]
    [InlineData(@"USB\VID_1234&PID_5678\123456", true)]
    [InlineData(@"HID\VID_1234&PID_5678&MI_00\7&abc&0&0000", true)]
    [InlineData(@"USB\VID_1234&PID_5678\..", false)]
    [InlineData(@"USB\VID_1234&PID_5678\abc\other", false)]
    [InlineData(@"USB\VID_1234&PID_5678\", false)]
    [InlineData("USB/VID_1234/abc", false)]
    [InlineData(null, false)]
    public void DeviceIdentityIsBoundedAndStructured(string? value, bool expected) =>
        Assert.Equal(expected, DeviceRollbackJournal.ValidDeviceId(value));

    public sealed record TestRecord(string Id);

    [Fact]
    public void DeviceJournalRejectsLegacyMalformedAndDuplicateRecords()
    {
        Assert.Empty(DeviceRollbackJournal.Decode<TestRecord>(null, r => r.Id));
        Assert.Empty(DeviceRollbackJournal.Decode<TestRecord>("1\n[]", r => r.Id));
        const string json = "[{\"Id\":\"USB\\\\VID_1234\\\\abc\"}]";
        Assert.Single(DeviceRollbackJournal.Decode<TestRecord>("1\n" + json, r => r.Id));
        Assert.Throws<InvalidDataException>(() => DeviceRollbackJournal.Decode<TestRecord>(json, r => r.Id));
        Assert.Throws<InvalidDataException>(() => DeviceRollbackJournal.Decode<TestRecord>("1\n[null]", r => r.Id));
        Assert.Throws<InvalidDataException>(() => DeviceRollbackJournal.Decode<TestRecord>("1\n[{\"Id\":\"USB\\\\VID_1234\\\\abc\"},{\"Id\":\"usb\\\\vid_1234\\\\ABC\"}]", r => r.Id));
        Assert.Throws<InvalidDataException>(() => DeviceRollbackJournal.Decode<TestRecord>("1\n" + new string(' ', 4096), r => r.Id));
    }
    [Fact]
    public void InterfaceRegistrationPreservesExistingValuesAndDistinguishesAbsentFromEmpty()
    {
        var original = new[] { "{11111111-2222-3333-4444-555555555555}" };
        var record = new UsbCapture.InterfaceRegistration(original);
        var applied = record.Applied();
        Assert.Equal(new[] { original[0], UsbCapture.InterfaceGuid.ToString("B") }, applied);
        record.RequireRecordedState(original);
        record.RequireRecordedState(applied);
        Assert.Throws<InvalidOperationException>(() => record.RequireRecordedState(null));
        Assert.False(UsbCapture.InterfaceRegistration.Same(null, []));
        var absent = new UsbCapture.InterfaceRegistration(null);
        absent.RequireRecordedState(null);
        Assert.Throws<InvalidOperationException>(() => absent.RequireRecordedState([]));
        var alreadyRegistered = new UsbCapture.InterfaceRegistration([UsbCapture.InterfaceGuid.ToString("D")]);
        Assert.Equal(alreadyRegistered.Original, alreadyRegistered.Applied());
    }

    [Fact]
    public void InterfaceRegistrationRejectsForeignChangesAndMalformedValues()
    {
        var record = new UsbCapture.InterfaceRegistration(null);
        Assert.Throws<InvalidOperationException>(() => record.RequireRecordedState(["{11111111-2222-3333-4444-555555555555}"]));
        Assert.Throws<InvalidDataException>(() => new UsbCapture.InterfaceRegistration(["invalid"]).Applied());
        Assert.Throws<InvalidDataException>(() => new UsbCapture.InterfaceRegistration([Guid.Empty.ToString()]).Applied());
    }

    [Fact]
    public void LegacyUsbRecordDoesNotPretendOriginalRegistrationWasAbsent()
    {
        var record = System.Text.Json.JsonSerializer.Deserialize<UsbCapture.CaptureRecord>(
            "{\"Id\":\"USB\\\\VID_1234\\\\abc\",\"ClassGuid\":null,\"Inf\":null}");
        Assert.NotNull(record);
        Assert.Null(record!.Registration);
        var known = record with { Registration = new UsbCapture.InterfaceRegistration(null) };
        Assert.NotNull(known.Registration);
        Assert.Null(known.Registration!.Original);
    }
}
