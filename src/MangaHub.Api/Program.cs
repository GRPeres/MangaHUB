using MangaHub.Api.Data;
using MangaHub.Api.Repositories;
using MangaHub.Api.Services;
using MangaHub.Core.Services;
using MangaHub.Infrastructure;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.HttpOverrides;
using System.Threading.RateLimiting;
using QuestPDF.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
QuestPDF.Settings.License = LicenseType.Community;

builder.Services.AddControllers();
builder.Services.AddOpenApi();
builder.Services.AddMangaHubInfrastructure(builder.Configuration);
var mangaHubOptions = builder.Configuration.GetSection("MangaHub").Get<MangaHubOptions>() ?? new MangaHubOptions();
var authentication = builder.Services.AddAuthentication();
authentication.AddCookie("External", options =>
{
    options.Cookie.Name = "mangahub_external";
    options.ExpireTimeSpan = TimeSpan.FromMinutes(10);
});
if (mangaHubOptions.GoogleAuth.IsConfigured)
{
    authentication.AddGoogle(GoogleDefaults.AuthenticationScheme, options =>
    {
        options.ClientId = mangaHubOptions.GoogleAuth.ClientId;
        options.ClientSecret = mangaHubOptions.GoogleAuth.ClientSecret;
        options.SignInScheme = "External";
        options.CallbackPath = "/auth/google/callback";
        options.Scope.Add("email");
        options.Events.OnCreatingTicket = context =>
        {
            if (context.User.TryGetProperty("email_verified", out var verified))
            {
                context.Identity?.AddClaim(new System.Security.Claims.Claim("email_verified", verified.GetBoolean().ToString().ToLowerInvariant()));
            }
            return Task.CompletedTask;
        };
        options.SaveTokens = false;
    });
}
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.WithOrigins(builder.Configuration["FrontendOrigin"] ?? "http://localhost:3000")
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials();
    });
});
builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy("login", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                Window = TimeSpan.FromMinutes(1),
                PermitLimit = 8,
                QueueLimit = 0,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst
            }));
});

builder.Services.AddScoped<DatabaseInitializer>();
builder.Services.AddScoped<UserRepository>();
builder.Services.AddScoped<CatalogRepository>();
builder.Services.AddScoped<DashboardRepository>();
builder.Services.AddScoped<ShelfRepository>();
builder.Services.AddScoped<SeriesRepository>();
builder.Services.AddScoped<ProgressRepository>();
builder.Services.AddScoped<NotificationRepository>();
builder.Services.AddScoped<UsageRepository>();
builder.Services.AddScoped<AdminIssueRepository>();
builder.Services.AddScoped<CurrentUserService>();
builder.Services.AddScoped<SessionCookieService>();
builder.Services.AddScoped<AuthService>();
builder.Services.AddSingleton<IEmailSender, SmtpEmailSender>();
builder.Services.AddScoped<AdminService>();
builder.Services.AddScoped<OneTimeTestAccountService>();
builder.Services.AddScoped<AdminOperationsService>();
builder.Services.AddScoped<ExtractionRepository>();
builder.Services.AddSingleton<ExtractionWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ExtractionWorker>());
builder.Services.AddHostedService<TranslationTimingCleanup>();
builder.Services.AddScoped<ArchiveRecoveryTelemetryService>();
builder.Services.AddScoped<MaintenanceWatchdogService>();
builder.Services.AddScoped<RemoteMaintenanceService>();
builder.Services.AddScoped<AdminIssueNotificationService>();
builder.Services.AddScoped<MangaDexTranslationCoverageService>();
builder.Services.AddScoped<MangaDexIdentityAuditService>();
builder.Services.AddScoped<MangaDexReleaseStallService>();
builder.Services.AddHostedService<IssueProposalScheduleWorker>();
builder.Services.AddSingleton<ChatGptProposalProvider>();
builder.Services.AddScoped<LabTranslator>();
builder.Services.AddScoped<ReaderTranslations>();
builder.Services.AddSingleton<TranslationPrefetchQueue>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TranslationPrefetchQueue>());
builder.Services.AddScoped<OpenLibraryService>();
builder.Services.AddScoped<MangaDexCatalogMatchService>();
builder.Services.AddScoped<MangaDexTitleMatchService>();
builder.Services.AddScoped<MangaUpdatesCatalogMatchService>();
builder.Services.AddScoped<CatalogIdentityEnrichmentService>();
builder.Services.AddScoped<MetadataService>();
builder.Services.AddScoped<CatalogService>();
builder.Services.AddScoped<DashboardService>();
builder.Services.AddScoped<ShelfService>();
builder.Services.AddScoped<ShelfExportService>();
builder.Services.AddScoped<LibraryService>();
builder.Services.AddScoped<SeriesService>();
builder.Services.AddScoped<ReaderService>();
builder.Services.AddSingleton<ReaderPreparationService>();
builder.Services.AddScoped<ProgressService>();
builder.Services.AddScoped<CatalogCacheService>();
builder.Services.AddScoped<NotificationService>();
builder.Services.AddScoped<UsageTrackingService>();
builder.Services.AddScoped<IssueReportingService>();

var app = builder.Build();
var forwardedHeaders = new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost
};
// The API is internal-only in Compose; nginx is the trusted reverse proxy.
forwardedHeaders.KnownNetworks.Clear();
forwardedHeaders.KnownProxies.Clear();
app.UseForwardedHeaders(forwardedHeaders);

using (var scope = app.Services.CreateScope())
{
    await scope.ServiceProvider.GetRequiredService<DatabaseInitializer>().InitializeAsync();
    _ = scope.ServiceProvider.GetRequiredService<IMangaDexChapterCache>();
}

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseCors();
app.UseRateLimiter();
app.UseAuthentication();
if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

app.MapControllers();

app.Run();
