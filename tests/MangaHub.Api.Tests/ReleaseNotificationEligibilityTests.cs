using MangaHub.Api.Services;

namespace MangaHub.Api.Tests;

public sealed class ReleaseNotificationEligibilityTests
{
    [Theory]
    [InlineData("20", true, "", "en", true)]
    [InlineData("19", true, "", "en", false)]
    [InlineData("20", false, "", "en", false)]
    [InlineData("20", true, "22", "en", false)]
    [InlineData("20", true, "", "fr", false)]
    [InlineData("21", true, "", "en", false)]
    public void AlertsOnlyReadersCaughtUpBeforeTheRelease(
        string current, bool isRead, string externalLatest, string language, bool expected)
    {
        var previous = new Dictionary<string, decimal> { ["en"] = 19, ["pt-br"] = 20, ["fr"] = 34 };

        Assert.Equal(expected, RemoteMaintenanceService.ShouldNotifyAboutRelease(
            current, isRead, externalLatest, "en,pt-br", language, 21, previous));
    }
}
