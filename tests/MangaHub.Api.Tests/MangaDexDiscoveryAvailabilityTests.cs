using System.Net;
using MangaHub.Infrastructure;
using MangaHub.Infrastructure.Sources;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace MangaHub.Api.Tests;

public sealed class MangaDexDiscoveryAvailabilityTests
{
    [Fact]
    public async Task ChecksInPreferenceOrderAndStopsAtFirstPageBearingMatch()
    {
        using var handler = new FeedHandler();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://mangadex.example") };
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var source = new MangaDexSource(client, Options.Create(new MangaHubOptions { MangaDexEnabled = true }), cache);

        var language = await source.CheckDiscoveryLanguageAsync(Guid.NewGuid(), ["pt-br", "en", "es"], CancellationToken.None);

        Assert.Equal("en", language);
        Assert.Equal(2, handler.Queries.Count);
        Assert.Contains("pt-br", handler.Queries[0]);
        Assert.Contains("=en", handler.Queries[1]);
        Assert.All(handler.Queries, query => Assert.Contains("includeUnavailable=0", query));
    }

    private sealed class FeedHandler : HttpMessageHandler
    {
        public List<string> Queries { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = request.RequestUri!.Query;
            Queries.Add(query);
            var result = query.Contains("pt-br", StringComparison.Ordinal)
                ? """{"data":[{"attributes":{"pages":0,"translatedLanguage":"pt-br"}}]}"""
                : """{"data":[{"attributes":{"pages":18,"translatedLanguage":"en"}}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(result) });
        }
    }
}
