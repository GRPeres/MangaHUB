using MangaHub.Core.Services;

namespace MangaHub.Core.Tests;

public sealed class CatalogMediaFormatsTests
{
    [Theory]
    [InlineData("Manhwa", "manhwa")]
    [InlineData("Korean Manhwa", "manhwa")]
    [InlineData("WEBTOON", "webtoon")]
    [InlineData("Light novel", "light_novel")]
    [InlineData("One-shot", "one_shot")]
    [InlineData("Unlisted edition", "Unlisted edition")]
    public void KnownFormatsAreCanonicalAndUnknownValuesArePreserved(string input, string expected) =>
        Assert.Equal(expected, CatalogMediaFormats.Normalize(input));
}
