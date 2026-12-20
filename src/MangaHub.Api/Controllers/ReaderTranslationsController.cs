using MangaHub.Api.Services;
using MangaHub.Core.Dto;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace MangaHub.Api.Controllers;

[ApiController, Route("api/admin/reader-translations"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ReaderTranslationsController(CurrentUserService users, ReaderTranslations beta,
    ILogger<ReaderTranslationsController> log) : ControllerBase, IAsyncActionFilter
{
    private Guid account;

    [NonAction]
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var user = await users.GetCurrentUserAsync(Request, HttpContext.RequestAborted);
        if (user == null) context.Result = Unauthorized();
        else if (!CurrentUserService.IsAdmin(user)) context.Result = StatusCode(403);
        else if (!beta.Configured && context.ActionDescriptor.RouteValues["action"] != nameof(Settings))
            context.Result = StatusCode(503);
        else
        {
            account = user.Id;
            await next();
        }
    }

    [HttpGet]
    public Task<BetaSettings> Settings(CancellationToken ct) => beta.Settings(account, ct);

    [HttpPost("preference")]
    public async Task<IActionResult> Preference([FromBody] bool enable, CancellationToken ct)
    {
        if (enable && !(await Settings(ct)).Available) return StatusCode(403);
        await beta.Put("preference", account.ToString(), enable, ct);
        return Ok(await Settings(ct));
    }

    [HttpGet("{session:guid}/{chapter:guid}/cached")]
    public async Task<IActionResult> Cached(Guid session, Guid chapter, CancellationToken ct, int start = 0, bool? opening = null)
    {
        var pages = await beta.Cached(account, session, chapter, ct, start, opening);
        return pages == null ? NotFound() : Ok(pages);
    }

    [HttpPost("{session:guid}/{chapter:guid}/{index:int}/stream")]
    public async Task StreamPage(Guid session, Guid chapter, int index, CancellationToken ct)
    {
        Response.ContentType = "application/x-ndjson";
        Response.Headers["X-Accel-Buffering"] = "no";
        async Task Send(TranslationPageEvent message)
        {
            await Response.WriteAsync(System.Text.Json.JsonSerializer.Serialize(message, System.Text.Json.JsonSerializerOptions.Web) + "\n", ct);
            await Response.Body.FlushAsync(ct);
        }

        TranslationPageEvent result;
        try
        {
            var page = await beta.Page(account, session, chapter, index, ct, () => Send(new(true)));
            result = new(false, page, page == null ? "Translation unavailable. Showing original." : null);
        }
        catch (ArgumentException ex)
        {
            result = new(false, Error: ex.Message, Retryable: ex.Message == LabTranslator.InvalidRegions,
                BudgetExhausted: ex.Message == ReaderTranslations.BudgetExhausted);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Translation unavailable for {Chapter} page {Index}", chapter, index);
            result = new(false, Error: "Translation unavailable. Retry or read the original.", Retryable: true);
        }
        await Send(result);
    }

    [HttpPost("{session:guid}/{chapter:guid}/{index:int}")]
    public async Task<IActionResult> Page(Guid session, Guid chapter, int index, CancellationToken ct)
    {
        try
        {
            var page = await beta.Page(account, session, chapter, index, ct);
            return page == null ? NotFound("Translation unavailable. Showing original.") : Ok(page);
        }
        catch (ArgumentException ex) { return BadRequest(ex.Message); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Translation unavailable for {Chapter} page {Index}", chapter, index);
            return StatusCode(503, "Translation unavailable. Retry or read the original.");
        }
    }

    [HttpPost("{session:guid}/finish")]
    public Task<bool> Finish(Guid session, CancellationToken ct) => beta.Finish(account, session, null, ct);

    [HttpPost("{session:guid}/review"), RequestSizeLimit(8192)]
    public Task<bool> Review(Guid session, TranslationReview review, CancellationToken ct) => beta.Finish(account, session, review, ct);

    [HttpGet("dashboard")]
    public Task<TranslationDashboard> Dashboard(CancellationToken ct) => beta.Dashboard(ct);

    [HttpPost("policy")]
    public async Task<IActionResult> Save(TranslationPolicy policy, CancellationToken ct)
    {
        if (policy.DailyPages is < 0 or > 10000 || policy.Mode is not ("hybrid" or "text" or "image")) return BadRequest();
        await beta.Put("policy", "current", policy, ct);
        return Ok(await Dashboard(ct));
    }
}
