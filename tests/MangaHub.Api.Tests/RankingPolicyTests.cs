using MangaHub.Api.Controllers;
using MangaHub.Api.Data;
using MangaHub.Api.Services;
using MangaHub.Core.Models;
using MangaHub.Core.Services;
using MangaHub.Infrastructure.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MangaHub.Api.Tests;

public class RankingPolicyTests
{
    private sealed class Session(Guid id) : ISessionTokenService
    {
        public string CreateToken(Guid userId, string username) => "sample";
        public Guid? ReadUserId(string token) => id;
    }

    private sealed class LocalPostgresFact : FactAttribute
    {
        public LocalPostgresFact()
        {
            if (Environment.GetEnvironmentVariable("MH_RANKING_TEST_PASSWORD") == null)
                Skip = "Requires an empty disposable PostgreSQL database on localhost:15485.";
        }
    }

    [LocalPostgresFact]
    public async Task PublishingRequiresAdminPreservesPreviousAndRejectsStaleUpdates()
    {
        var connection = new Npgsql.NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1", Port = 15485, Database = "ranking_test", Username = "postgres",
            Password = Environment.GetEnvironmentVariable("MH_RANKING_TEST_PASSWORD")
        };
        await using var db = new MangaHubDbContext(new DbContextOptionsBuilder<MangaHubDbContext>()
            .UseNpgsql(connection.ConnectionString).Options);
        Assert.True(await db.Database.EnsureCreatedAsync());
        var init = new DatabaseInitializer(db);
        await init.InitializeAsync();
        var user = new MangaUser { Username = "RankingTest", Role = "user" };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        var api = new RecommendationsController(new CurrentUserService(db, new Session(user.Id)), db, null!)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        api.Request.Headers.Authorization = "Bearer sample";
        var update = new PublishShelfRule(0, new(80, 10, 60));
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(await api.Publish(update, default)).StatusCode);
        user.Role = "admin";
        await db.SaveChangesAsync();
        Assert.IsType<BadRequestObjectResult>(await api.Publish(new(0, new(100, 20)), default));
        var saved = Assert.IsType<ShelfPolicy>(Assert.IsType<OkObjectResult>(await api.Publish(update, default)).Value);
        Assert.Equal(new ShelfPolicy(1, update.Mix, new()), saved);
        await init.InitializeAsync();
        Assert.IsType<ConflictObjectResult>(await api.Publish(update, default));
        var data = Assert.IsType<OkObjectResult>(await api.Get(rankingLab: true));
        Assert.Equal(saved, Assert.IsType<RankingSnapshot>(data.Value).Policy);
        var rollback = Assert.IsType<OkObjectResult>(await api.Publish(new(1, saved.Previous!), default));
        Assert.Equal(new RankingMix(), Assert.IsType<ShelfPolicy>(rollback.Value).Mix);
    }
}
