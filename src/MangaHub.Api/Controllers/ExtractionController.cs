using MangaHub.Api.Repositories;
using MangaHub.Api.Services;
using MangaHub.Core.Dto;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace MangaHub.Api.Controllers;

[ApiController, Route("api/admin/text-extraction"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ExtractionController(CurrentUserService users, ExtractionRepository repo,
    ExtractionWorker worker, LabTranslator translator) : ControllerBase, IAsyncActionFilter
{
    [NonAction]
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var user = await users.GetCurrentUserAsync(Request, HttpContext.RequestAborted);
        if (user == null) context.Result = Unauthorized();
        else if (!CurrentUserService.IsAdmin(user)) context.Result = StatusCode(403);
        else if (!repo.Enabled && context.ActionDescriptor.RouteValues["action"] != nameof(State))
            context.Result = StatusCode(503);
        else
        {
            var result = await next();
            if (result.Exception is IOException or InvalidDataException)
            {
                result.ExceptionHandled = true;
                result.Result = NotFound("Page unavailable. Check the cache or archive.");
            }
        }
    }

    [HttpGet]
    public async Task<LabState> State(CancellationToken ct) => !repo.Enabled ? new(false, [], [], null) :
        new(true, await repo.Inventory(ct), (await repo.List<LabReference>("reference", "", ct)).Select(r => r.Page).ToArray(), worker.Current, translator.Enabled);

    [HttpPost("translate"), RequestSizeLimit(4096)]
    public async Task<IActionResult> Translate(TranslationRequest request, CancellationToken ct)
    {
        if (!translator.Enabled) return StatusCode(503, "Configure lab translation and ChatGPT first.");
        if (!LabTranslator.Valid(request)) return BadRequest("Invalid translation settings.");
        try { return Ok(await translator.Translate(request, ct)); }
        catch (ArgumentException ex) { return BadRequest(ex.Message); }
        catch (ChatGptRequestException ex) { return StatusCode(502, ex.Message); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return StatusCode(504, "Translation timed out. Try one page."); }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.Text.Json.JsonException or KeyNotFoundException)
        { return StatusCode(502, "Translation failed. Check ChatGPT access and retry one page."); }
    }

    [HttpGet("page/{id:guid}/{index:int}")]
    public async Task<LabPreview> Page(Guid id, int index, CancellationToken ct)
    {
        var (page, image) = await repo.Read(id, index, ct);
        return new(page, $"data:{image.ContentType};base64,{Convert.ToBase64String(image.Bytes)}",
            await repo.List<LabResult>("result", ExtractionRepository.ResultKey(page), ct),
            (await repo.List<LabReference>("reference", ExtractionRepository.Key(page), ct)).SingleOrDefault());
    }

    [HttpGet("run")]
    public IActionResult Run() => Ok(worker.Current);

    [HttpPost("run")]
    public IActionResult Start(LabRequest request) =>
        request.Direction is not ("auto" or "rtl" or "ltr") ||
        request.Mode is not ("page" or "measure" or "chapter" or "compare" or "benchmark") ? BadRequest() :
        worker.Start(request) is { } run ? Ok(run) : Conflict("Another extraction is running.");

    [HttpPost("cancel")]
    public IActionResult Cancel([FromBody] Guid id)
    {
        worker.Cancel(id);
        return Ok(true);
    }

    [HttpPost("reference"), RequestSizeLimit(1048576)]
    public async Task<IActionResult> Save(LabReference reference, CancellationToken ct)
    {
        var page = reference.Page;
        if (reference.Direction is not ("auto" or "rtl" or "ltr")) return BadRequest();
        if (reference.Regions.Length > 500 || reference.Regions.Any(r => r is null ||
            r.Text is null || r.Text.Length > 4096 || r.Bounds is not [>= 0, >= 0, > 0, > 0] ||
            r.Bounds[0] + r.Bounds[2] > 1.000001 || r.Bounds[1] + r.Bounds[3] > 1.000001 ||
            r.Type is not ("dialogue" or "narration" or "credits" or "effect" or "uncertain" or "watermark" or "page-number")) ||
            !reference.Regions.Select(r => r.ReadingOrder).Order().SequenceEqual(Enumerable.Range(1, reference.Regions.Length)))
            return BadRequest("Check region bounds and number the regions from 1 without duplicates.");
        if ((await repo.Read(page.ChapterId, page.PageIndex, ct)).Page != page) return Conflict("Page changed.");
        await repo.Put("reference", ExtractionRepository.Key(page), reference, ct);
        return Ok(true);
    }

    [HttpPost("remove")]
    public async Task<bool> Remove(LabPage page, CancellationToken ct)
    {
        await repo.Delete(page, ct);
        return true;
    }
}
