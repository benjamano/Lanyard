using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Enum;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Lanyard.Tests.Integration;

// Adding a party's laser games and printing its certificate through the real pipeline: any staff at
// the party's location, and nobody else.
[TestClass]
public class PartyLaserGameIntegrationTests : AgentWorkTestBase
{
    private const string Get = "lanyard_party_laser_games_get", Add = "lanyard_party_laser_games_add", Remove = "lanyard_party_laser_games_remove", Certificate = "lanyard_party_certificate";

    [TestInitialize]
    public Task Setup() => TurnOnAsync(CompanyFeature.Parties);

    private async Task<(Guid Party, Guid Game)> SeedAsync(int locationId)
    {
        PartyBooking party = null!;
        GameResult game = null!;
        await WithDbAsync(async (ctx, _) =>
        {
            int company = (await ctx.Locations.IgnoreQueryFilters().SingleAsync(x => x.Id == locationId)).CompanyId;
            DateTime start = DateTime.UtcNow.AddMinutes(-60);
            Client kiosk = new() { Id = Guid.NewGuid(), CompanyId = company, Name = $"Arena {locationId}", LocationId = locationId };
            party = new() { Id = Guid.NewGuid(), CompanyId = company, LocationId = locationId, StartUtc = start, EndUtc = start.AddHours(2), PartyType = "Laser", ChildName = "Zebedee", ContactName = "Sam Parent", ExpectedChildren = 12 };
            game = new()
            {
                Id = Guid.NewGuid(), CompanyId = company, ClientId = kiosk.Id, StartedAtUtc = start.AddMinutes(5), PlayedAtUtc = start.AddMinutes(15), DurationSeconds = 600,
                PlayerScores = [new GameResultPlayerScore { Id = Guid.NewGuid(), GunId = 1, Team = Team.Red, Score = 4480 }, new GameResultPlayerScore { Id = Guid.NewGuid(), GunId = 2, Team = Team.Green, Score = 3000 }]
            };
            ctx.AddRange(kiosk, party, game);
            await ctx.SaveChangesAsync();
        });

        return (party.Id, game.Id);
    }

    private async Task<HttpClient> SignInToAppAsync(string userName)
    {
        HttpClient client = _factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        HttpResponseMessage login = await client.PostAsJsonAsync("/api/auth/login", new LoginDto { Username = userName, Password = Password, LocationId = Ipswich });
        Assert.IsTrue(login.IsSuccessStatusCode, $"{(int)login.StatusCode} {await login.Content.ReadAsStringAsync()}");

        return client;
    }

    [TestMethod]
    public async Task Staff_AddPrintAndRemove_WithoutSeeingAName()
    {
        (Guid party, Guid game) = await SeedAsync(Ipswich);
        (string userId, McpClient staff) = await SignInAsync("laserstaff", "Staff");
        await using McpClient _s = staff;

        Assert.AreEqual(game, Id(Items(await CallAsync(staff, Get, new { partyId = party }), "suggested").Single(), "gameId"));
        await RefusalAsync(staff, Certificate, new { partyId = party });

        JsonElement added = await CallAsync(staff, Add, new { partyId = party, gameIds = new[] { game } });
        Assert.AreEqual(4480, Items(added, "topScore").Single().GetProperty("score").GetInt32());
        Assert.IsFalse(added.GetRawText().Contains("Zebedee"));
        await WithDbAsync(async (ctx, _) => Assert.AreEqual(userId, (await ctx.PartyLaserGames.SingleAsync()).AddedByUserId));

        CallToolResult pdf = await staff.CallToolAsync(Certificate, new Dictionary<string, object?> { ["partyId"] = party });
        Assert.IsFalse(pdf.IsError == true);

        using HttpClient app = await SignInToAppAsync("laserstaff");
        HttpResponseMessage page = await app.GetAsync($"/api/parties/{party}/certificate?for=gun&game={game}&gun=2");
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
        Assert.AreEqual("application/pdf", page.Content.Headers.ContentType?.MediaType);
        Assert.IsTrue(page.Headers.CacheControl?.NoStore == true);
        Assert.IsFalse(page.Content.Headers.ToString().Contains("Zebedee"), "The file's name says whose party it was.");
        Assert.AreEqual(HttpStatusCode.OK, (await app.GetAsync($"/api/parties/{party}/certificate?for=teams")).StatusCode);
        Assert.AreNotEqual(HttpStatusCode.OK, (await app.GetAsync($"/api/parties/{party}/certificate?for=everyone")).StatusCode);

        await CallAsync(staff, Remove, new { partyId = party, gameIds = new[] { game } });
        Assert.AreEqual(HttpStatusCode.NotFound, (await app.GetAsync($"/api/parties/{party}/certificate?for=top-score")).StatusCode);
    }

    [TestMethod]
    public async Task AnotherLocationOrCompany_IsOutOfReach()
    {
        int company = 0;
        Location acrossTown = null!;
        await WithDbAsync(async (ctx, _) =>
        {
            company = (await ctx.Locations.SingleAsync(x => x.Id == Ipswich)).CompanyId;
            acrossTown = new() { Name = "Across town", CompanyId = company };
            ctx.Locations.Add(acrossTown);
            await ctx.SaveChangesAsync();
        });
        await SetFeatureAsync(CompanyFeature.Parties, acrossTown.Id, true);
        (_, int elsewhere) = await AddOtherCompanyAsync();

        (Guid townParty, Guid townGame) = await SeedAsync(acrossTown.Id);
        (Guid theirParty, Guid theirGame) = await SeedAsync(elsewhere);
        (Guid ours, _) = await SeedAsync(Ipswich);
        (_, McpClient staff) = await SignInAsync("laserstaff", "Staff");
        (_, McpClient admin) = await SignInAsync("laseradmin", "Admin");
        await using McpClient _s = staff;
        await using McpClient _a = admin;
        using HttpClient staffApp = await SignInToAppAsync("laserstaff"), adminApp = await SignInToAppAsync("laseradmin");

        // Both parties have a certificate to print, so only the access check stands in the way.
        await WithDbAsync(async (ctx, _) =>
        {
            foreach ((Guid party, Guid game) in new[] { (townParty, townGame), (theirParty, theirGame) })
            {
                int owner = (await ctx.PartyBookings.IgnoreQueryFilters().SingleAsync(x => x.Id == party)).CompanyId;
                ctx.PartyLaserGames.Add(new PartyLaserGame { Id = Guid.NewGuid(), CompanyId = owner, PartyBookingId = party, GameResultId = game, AddedUtc = DateTime.UtcNow });
            }

            await ctx.SaveChangesAsync();
        });

        foreach ((McpClient agent, HttpClient app, Guid party, Guid game) in new[] { (staff, staffApp, townParty, townGame), (staff, staffApp, theirParty, theirGame), (admin, adminApp, theirParty, theirGame) })
        {
            await RefusalAsync(agent, Get, new { partyId = party });
            await RefusalAsync(agent, Add, new { partyId = party, gameIds = new[] { game } });
            await RefusalAsync(agent, Remove, new { partyId = party, gameIds = new[] { game } });
            await RefusalAsync(agent, Certificate, new { partyId = party });
            Assert.AreEqual(HttpStatusCode.NotFound, (await app.GetAsync($"/api/parties/{party}/certificate?for=top-score")).StatusCode);
        }

        // Nor can their game be put on one of ours.
        await RefusalAsync(staff, Add, new { partyId = ours, gameIds = new[] { theirGame } });
        Assert.AreEqual(HttpStatusCode.OK, (await adminApp.GetAsync($"/api/parties/{townParty}/certificate?for=top-score")).StatusCode, "An Admin can use any location of their company.");
        await WithDbAsync(async (ctx, _) => Assert.AreEqual(2, await ctx.PartyLaserGames.IgnoreQueryFilters().CountAsync(x => x.IsActive)));
    }

    [TestMethod]
    public async Task SignedOut_GetsNoCertificate()
    {
        (Guid party, _) = await SeedAsync(Ipswich);
        using HttpClient client = _factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        Assert.AreNotEqual(HttpStatusCode.OK, (await client.GetAsync($"/api/parties/{party}/certificate?for=top-score")).StatusCode);
    }

    [TestMethod]
    public async Task Manager_SetsWhichPartiesPlay_AndStaffCant()
    {
        const string set = "lanyard_party_settings_set_laser_tag";
        (_, McpClient manager) = await SignInAsync("lasermanager", "Manager");
        (_, McpClient staff) = await SignInAsync("laserstaff", "Staff");
        await using McpClient _m = manager;
        await using McpClient _s = staff;
        await AssertNoToolsAsync(staff, set);

        JsonElement laser = (await CallAsync(manager, set, new { words = "laser,  lazer", gamesPerParty = 3, addGamesAutomatically = true })).GetProperty("laserTag");
        Assert.AreEqual("laser, lazer", laser.GetProperty("words").GetString());

        laser = (await CallAsync(manager, set, new { words = "" })).GetProperty("laserTag");
        Assert.AreEqual(JsonValueKind.Null, laser.TryGetProperty("words", out JsonElement words) ? words.ValueKind : JsonValueKind.Null);
        Assert.AreEqual(3, laser.GetProperty("gamesPerParty").GetInt32());
        Assert.IsTrue(laser.GetProperty("addGamesAutomatically").GetBoolean());
        await RefusalAsync(manager, set, new { gamesPerParty = 0 });
    }
}
