using OpenLeapStartManager.Core.Models;

namespace OpenLeapStartManager.Tests;

public class DeviceFamilyTests
{
    [Theory]
    [InlineData(DeviceFamily.Delo, "DELO", "leapstart")]
    [InlineData(DeviceFamily.Holo, "HOLO", "leapstartHolo")]
    [InlineData(DeviceFamily.Hlo2, "HLO2", "leapstartHolo2019")]
    [InlineData(DeviceFamily.Lssb, "LSSB", "leapstartPen")]
    public void Extensions_ReturnExpectedPrefixesAndCatalogStems(
        DeviceFamily family,
        string expectedPrefix,
        string expectedCatalogStem)
    {
        Assert.Equal(expectedPrefix, family.ToPackagePrefix());
        Assert.Equal(expectedCatalogStem, family.ToCatalogFileStem());
    }

    [Theory]
    [InlineData("DELO", DeviceFamily.Delo)]
    [InlineData("delo-0x0042001D-000000", DeviceFamily.Delo)]
    [InlineData("HOLO-0x0042001D-000000", DeviceFamily.Holo)]
    [InlineData("HLO2-0x00010001-000000", DeviceFamily.Hlo2)]
    [InlineData("LSSB-0x00010001-000000", DeviceFamily.Lssb)]
    public void TryParseFromPrefix_ParsesValidPrefixesAndPackageIds(string input, DeviceFamily expected)
    {
        Assert.True(DeviceFamilyExtensions.TryParseFromPrefix(input, out var parsed));
        Assert.Equal(expected, parsed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("UNKNOWN-0x0001")]
    public void TryParseFromPrefix_ReturnsFalseForInvalidInputs(string? input)
    {
        Assert.False(DeviceFamilyExtensions.TryParseFromPrefix(input, out _));
    }

    [Theory]
    [InlineData((ushort)0x0041, DeviceFamily.Delo)]
    [InlineData((ushort)0x0043, DeviceFamily.Delo)]
    [InlineData((ushort)0x0050, DeviceFamily.Holo)]
    public void TryFromUsbProductId_MapsKnownLeapStartPids(ushort pid, DeviceFamily expected)
    {
        Assert.True(DeviceFamilyExtensions.TryFromUsbProductId(pid, out var family));
        Assert.Equal(expected, family);
    }

    [Fact]
    public void TryFromUsbProductId_ReturnsFalseForUnknownPid()
    {
        Assert.False(DeviceFamilyExtensions.TryFromUsbProductId(0x9999, out _));
    }

    [Theory]
    [InlineData(DeviceFamily.Delo, "LeapStart (Audio)", "DELO")]
    [InlineData(DeviceFamily.Holo, "LeapStart 3D", "HOLO")]
    [InlineData(DeviceFamily.Hlo2, "LeapStart 3D (2019)", "HLO2")]
    [InlineData(DeviceFamily.Lssb, "LeapStart Go (Pen)", "LSSB")]
    public void Extensions_ReturnFriendlyDisplayNamesAndHardwareDescriptions(
        DeviceFamily family,
        string expectedDisplayName,
        string expectedPrefixInDescription)
    {
        Assert.Equal(expectedDisplayName, family.ToDisplayName());
        var description = family.ToHardwareDescription();
        Assert.False(string.IsNullOrWhiteSpace(description));
        Assert.Contains(expectedPrefixInDescription, description, StringComparison.Ordinal);
    }
}
