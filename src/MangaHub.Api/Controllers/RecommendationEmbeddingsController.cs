using MangaHub.Api.Services;
using System.Security.Cryptography;
using System.Text;
using MangaHub.Core.Dto;
using MangaHub.Core.Services;
using MangaHub.Infrastructure.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MangaHub.Api.Controllers;

[ApiController]
[Route("api/admin/recommendation-embeddings")]
public sealed class RecommendationEmbeddingsController(CurrentUserService currentUsers, MangaHubDbContext db,
    IConfiguration configuration) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Export(CancellationToken token)
    {
        var user = await currentUsers.GetCurrentUserAsync(Request, token);
        if (user is null) return Unauthorized();
        if (!CurrentUserService.IsAdmin(user)) return StatusCode(403);
        return await ExportPendingAsync(MangaEmbedding.BatchLimit, token);
    }

    [HttpGet("coverage")]
    public async Task<IActionResult> Coverage(CancellationToken token)
    {
        var user = await currentUsers.GetCurrentUserAsync(Request, token);
        if (user is null) return Unauthorized();
        if (!CurrentUserService.IsAdmin(user)) return StatusCode(403);
        Response.Headers.CacheControl = "no-store";
        var (_, coverage) = await ReadCatalogAsync(0, token);
        return Ok(coverage);
    }

    [HttpGet("/internal/recommendation-embeddings")]
    public async Task<IActionResult> ExportForEncoder(CancellationToken token)
    {
        if (!HasEncoderToken()) return Unauthorized();
        return await ExportPendingAsync(MangaEmbedding.AutomaticBatchLimit, token);
    }

    private async Task<IActionResult> ExportPendingAsync(int limit, CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        var (items, coverage) = await ReadCatalogAsync(limit, token);
        return Ok(new EmbeddingExport(MangaEmbedding.Model, MangaEmbedding.Dimensions, coverage.Pending, items));
    }

    private async Task<(List<EmbeddingExportItem> Items, EmbeddingCoverage Coverage)> ReadCatalogAsync(int limit, CancellationToken token)
    {
        var catalog = await db.MangaEntries.AsNoTracking()
            .OrderBy(row => row.Id).Select(row => new { row.Id, row.Title, row.Description, row.Category,
                row.RecommendationEmbeddingModel, row.RecommendationEmbeddingFingerprint,
                Bytes = row.RecommendationEmbedding == null ? 0 : row.RecommendationEmbedding.Length }).ToListAsync(token);
        var pending = 0;
        var ready = 0;
        var noSynopsis = 0;
        var items = new List<EmbeddingExportItem>();
        foreach (var row in catalog)
        {
            if (MangaEmbedding.Input(row.Description, row.Category) is not { } text)
            {
                noSynopsis++;
                continue;
            }
            var fingerprint = MangaEmbedding.Fingerprint(text);
            if (row.RecommendationEmbeddingModel == MangaEmbedding.Model && row.RecommendationEmbeddingFingerprint == fingerprint
                && row.Bytes == MangaEmbedding.Dimensions * sizeof(float))
            {
                ready++;
                continue;
            }
            pending++;
            if (items.Count < limit) items.Add(new(row.Id, row.Title, fingerprint, text));
        }
        return (items, new(ready, pending, noSynopsis));
    }

    [HttpPost]
    [RequestSizeLimit(MangaEmbedding.ImportBytes)]
    public async Task<IActionResult> Import(EmbeddingImport upload, CancellationToken token)
    {
        var user = await currentUsers.GetCurrentUserAsync(Request, token);
        if (user is null) return Unauthorized();
        if (!CurrentUserService.IsAdmin(user)) return StatusCode(403);
        return await StoreAsync(upload, MangaEmbedding.BatchLimit, token);
    }

    [HttpPost("/internal/recommendation-embeddings")]
    [RequestSizeLimit(MangaEmbedding.ImportBytes)]
    public async Task<IActionResult> ImportFromEncoder(EmbeddingImport upload, CancellationToken token)
    {
        if (!HasEncoderToken()) return Unauthorized();
        return await StoreAsync(upload, MangaEmbedding.AutomaticBatchLimit, token);
    }

    private bool HasEncoderToken()
    {
        var expected = configuration["MangaHub:RecommendationEmbeddings:EncoderToken"];
        var supplied = Request.Headers["X-MangaHub-Encoder-Token"].ToString();
        return expected is { Length: >= 32 } && supplied.Length == expected.Length
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(supplied));
    }

    private async Task<IActionResult> StoreAsync(EmbeddingImport upload, int limit, CancellationToken token)
    {
        if (upload.Model != MangaEmbedding.Model || upload.Dimensions != MangaEmbedding.Dimensions
            || upload.Items is not { Count: > 0 } || upload.Items.Count > limit)
            return BadRequest("Wrong model, dimensions, or batch size.");

        var ids = upload.Items.Where(item => item is not null).Select(item => item.Id).Distinct().ToArray();
        var catalog = await db.MangaEntries.AsNoTracking().Where(row => ids.Contains(row.Id))
            .Select(row => new { row.Id, row.Description, row.Category }).ToDictionaryAsync(row => row.Id, token);
        var imported = 0;
        var stale = 0;
        var invalid = 0;
        var seen = new HashSet<Guid>();
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        foreach (var item in upload.Items.OrderBy(item => item?.Id))
        {
            if (item is null || !seen.Add(item.Id) || MangaEmbedding.Pack(item.Vector) is not { } bytes)
            {
                invalid++;
                continue;
            }
            if (!catalog.TryGetValue(item.Id, out var row) || MangaEmbedding.Input(row.Description, row.Category) is not { } input
                || MangaEmbedding.Fingerprint(input) != item.Fingerprint)
            {
                stale++;
                continue;
            }
            var updated = await db.MangaEntries.Where(manga => manga.Id == item.Id && manga.Description == row.Description && manga.Category == row.Category)
                .ExecuteUpdateAsync(set => set.SetProperty(manga => manga.RecommendationEmbedding, bytes)
                    .SetProperty(manga => manga.RecommendationEmbeddingModel, MangaEmbedding.Model)
                    .SetProperty(manga => manga.RecommendationEmbeddingFingerprint, item.Fingerprint), token);
            if (updated == 1) imported++;
            else stale++;
        }
        await transaction.CommitAsync(token);
        return Ok(new EmbeddingImportResult(imported, stale, invalid));
    }
}
