using MangaHub.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace MangaHub.Api.Controllers;

[ApiController]
[Route("api/metadata")]
public sealed class MetadataController(MetadataService metadata) : ControllerBase
{
    [HttpGet("search")]
    public async Task<IActionResult> Search([FromQuery] string q, [FromQuery] bool includeOpenLibrary, CancellationToken cancellationToken) =>
        Ok(await metadata.SearchAsync(q, includeOpenLibrary, cancellationToken));

    [HttpGet("search/stream")]
    public async Task SearchStream([FromQuery] string q, CancellationToken cancellationToken)
    {
        Response.ContentType = "application/x-ndjson";
        Response.Headers.CacheControl = "no-store, no-transform";
        Response.Headers["X-Accel-Buffering"] = "no";
        var final = await metadata.SearchAsync(q, false, cancellationToken, Publish);
        await Publish(final);

        async Task Publish(List<MangaHub.Core.Dto.MetadataResult> results)
        {
            await Response.WriteAsync(System.Text.Json.JsonSerializer.Serialize(results,
                System.Text.Json.JsonSerializerOptions.Web) + "\n", cancellationToken);
            await Response.Body.FlushAsync(cancellationToken);
        }
    }

    [HttpGet("mangadex-match")]
    public async Task<IActionResult> FindMangaDexMatch([FromQuery] string malId, [FromQuery] string title, CancellationToken cancellationToken)
    {
        var match = await metadata.FindMangaDexMatchAsync(malId, title, cancellationToken);
        return match is null ? NoContent() : Ok(match);
    }

    [HttpGet("mangaupdates-match")]
    public async Task<IActionResult> FindMangaUpdatesMatch(
        [FromQuery] string title,
        [FromQuery] string mediaType,
        [FromQuery] int? firstPublishYear,
        CancellationToken cancellationToken)
    {
        var match = await metadata.FindMangaUpdatesMatchAsync(title, mediaType, firstPublishYear, cancellationToken);
        return match is null ? NoContent() : Ok(match);
    }

    [HttpGet("mangadex-title-match")]
    public async Task<IActionResult> FindMangaDexTitleMatch([FromQuery] string title, CancellationToken cancellationToken)
    {
        var match = await metadata.FindMangaDexTitleMatchAsync(title, cancellationToken);
        return match is null ? NoContent() : Ok(match);
    }

    [HttpGet("mangadex/{mangaDexId}")]
    public async Task<IActionResult> GetMangaDexMetadata(string mangaDexId, CancellationToken cancellationToken)
    {
        var result = await metadata.GetMangaDexMetadataAsync(mangaDexId, cancellationToken);
        return result is null ? NoContent() : Ok(result);
    }

    [HttpGet("mangaupdates/{mangaUpdatesId}")]
    public async Task<IActionResult> GetMangaUpdatesMetadata(string mangaUpdatesId, CancellationToken cancellationToken)
    {
        var result = await metadata.GetMangaUpdatesMetadataAsync(mangaUpdatesId, cancellationToken);
        return result is null ? NoContent() : Ok(result);
    }
}
