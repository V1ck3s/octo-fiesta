using octo_fiesta.Services.Common;
using octo_fiesta.Services.SquidWTF;

namespace octo_fiesta.Tests;

public class SquidWTFQualityTests
{
    [Theory]
    [InlineData(null, "FLAC_24")]
    [InlineData("HI_RES_LOSSLESS", "FLAC_24")]
    [InlineData("LOSSLESS", "FLAC_16")]
    [InlineData("HIGH", "AAC_320")]
    [InlineData("LOW", "AAC_96")]
    public void TidalQualityLabel_MatchesTheLabelADownloadStores(string? configured, string expected)
    {
        Assert.Equal(expected, SquidWTFQuality.TidalQualityLabel(configured));
    }

    [Theory]
    [InlineData("AAC_320", null, true)]
    [InlineData("FLAC_16", "HI_RES_LOSSLESS", true)]
    [InlineData("AAC_320", "LOSSLESS", true)]
    [InlineData("FLAC_24", "HI_RES_LOSSLESS", false)]
    [InlineData("FLAC_16", "LOSSLESS", false)]
    [InlineData("FLAC_16", "HIGH", false)]
    public void TidalQualityLabel_LetsTheUpgradeCheckRankTiers(string stored, string? configured, bool upgrade)
    {
        Assert.Equal(upgrade, QualityHelper.ShouldUpgrade(stored, SquidWTFQuality.TidalQualityLabel(configured)));
    }
}
