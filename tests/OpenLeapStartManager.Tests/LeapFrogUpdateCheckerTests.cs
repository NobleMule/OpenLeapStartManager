using OpenLeapStartManager.Catalog;

namespace OpenLeapStartManager.Tests;

public class LeapFrogUpdateCheckerTests
{
    private const string SampleVersionDictionaryXml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE LfVersionInfo>
        <LfVersionInfo version="1.0" name="LeapFrogConnectPCVersionDictionary">
          <Component>
            <Name>LeapStart Plugin</Name>
            <pid>0041</pid>
            <Version>4.6.4.500</Version>
            <Date>1/10/2023</Date>
            <Url>https://lfd.leapfrog.com/lfb/en/pc/LeapStart_old.msi</Url>
            <Checksum>AAAA</Checksum>
            <Size>12345</Size>
            <Type>Plugin</Type>
          </Component>
          <Component>
            <Name>LeapStart Plugin</Name>
            <pid>0041</pid>
            <Version>4.6.5.523</Version>
            <Date>5/20/2024</Date>
            <Url>https://lfd.leapfrog.com/lfb/en/pc/LeapStart_new.msi</Url>
            <Checksum>BBBB</Checksum>
            <Size>67890</Size>
            <Type>Plugin</Type>
          </Component>
          <Component>
            <Name>LeapFrog Connect</Name>
            <pid>0000</pid>
            <Version>4.6.5.523</Version>
            <Date>5/20/2024</Date>
            <Url>https://lfd.leapfrog.com/lfb/en/pc/LeapFrogConnect.msi</Url>
            <Checksum>CCCC</Checksum>
            <Size>99999</Size>
            <Type>Application</Type>
          </Component>
        </LfVersionInfo>
        """;

    [Fact]
    public void ParseVersionDictionaryXml_ParsesDtdManifestAndSelectsLatestVersions()
    {
        var components = LeapFrogUpdateChecker.ParseVersionDictionaryXml(SampleVersionDictionaryXml);

        Assert.Equal(3, components.Count);

        var latest = LeapFrogUpdateChecker.GetLatestPerComponent(components);
        Assert.Equal(2, latest.Count);

        var plugin = Assert.Single(latest, c => c.Name == "LeapStart Plugin");
        Assert.Equal("4.6.5.523", plugin.Version);
        Assert.Equal(67890, plugin.SizeBytes);
        Assert.Equal("Plugin", plugin.Type);

        var connect = Assert.Single(latest, c => c.Name == "LeapFrog Connect");
        Assert.Equal("4.6.5.523", connect.Version);
    }
}
