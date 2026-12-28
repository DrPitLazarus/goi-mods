using GoiModInstaller.Core.Services;
using Xunit;

namespace GoiModInstaller.Tests;

public class VersionHelperTests
{
    [Theory]
    [InlineData("700", "700.0.0")]
    [InlineData("521.1", "521.1.0")]
    [InlineData("0.3.0", "0.3.0")]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("1.0.0.0", "1.0.0")]
    [InlineData("0.1.0-beta.1", "0.1.0")]
    public void TryNormalize_ParsesExpectedVersions(string input, string expected)
    {
        var ok = VersionHelper.TryNormalize(input, out var normalized, out _);

        Assert.True(ok);
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("SCS700", "SCS", 486, true, "700.0.0")]
    [InlineData("SCS521.1", "SCS", 486, true, "521.1.0")]
    [InlineData("SCS486", "SCS", 486, true, "486.0.0")]
    [InlineData("SCS485", "SCS", 486, false, "")]
    [InlineData("Installer-SCS595", "SCS", 486, false, "")]
    [InlineData("CustomKit@0.1.0", "CustomKit@", null, true, "0.1.0")]
    [InlineData("DataKit@0.3.0", "DataKit@", null, true, "0.3.0")]
    [InlineData("GoiModInstaller@1.2.0", "GoiModInstaller@", null, true, "1.2.0")]
    public void TryParseTagVersion_RespectsPrefixAndMinMajor(
        string tag,
        string prefix,
        int? minMajor,
        bool expectedOk,
        string expectedNormalized)
    {
        var ok = VersionHelper.TryParseTagVersion(tag, prefix, minMajor, out var normalized, out _);

        Assert.Equal(expectedOk, ok);
        if (expectedOk)
            Assert.Equal(expectedNormalized, normalized);
    }

    [Theory]
    [InlineData("595.0.0", "700.0.0", true)]
    [InlineData("700.0.0", "700.0.0", false)]
    [InlineData("701.0.0", "700.0.0", false)]
    [InlineData("0.2.9", "0.3.0", true)]
    [InlineData("0.3.0", "0.3.0", false)]
    public void IsOutdated_ComparesCorrectly(string current, string latest, bool expectedOutdated)
    {
        Assert.Equal(expectedOutdated, VersionHelper.IsOutdated(current, latest));
    }
}
