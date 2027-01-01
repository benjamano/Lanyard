using System.Net;
using Lanyard.App.Components.Parties.Diary;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lanyard.Tests.Integration;

// Booking a party asks for the room first and how many are coming on the next step.
[TestClass]
public class PartyFormRoomSizeTests
{
    private const string Small = "holds 20, party of 21";

    private static CustomWebApplicationFactory _factory = null!;

    [ClassInitialize]
    public static async Task Start(TestContext _)
    {
        _factory = new CustomWebApplicationFactory();
        _factory.CreateClient();

        using IServiceScope scope = _factory.Services.CreateScope();
        ApplicationDbContext ctx = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        ctx.PartyRooms.AddRange(Room("Den", 20), Room("Hall", null));
        await ctx.SaveChangesAsync();
    }

    [ClassCleanup]
    public static void Stop() => _factory.Dispose();

    [TestMethod]
    [DataRow("Den", 21, true)]
    [DataRow("den", 21, true)]
    [DataRow("Den", 20, false)]
    [DataRow("Den", null, false)]
    [DataRow("Hall", 21, false)]
    [DataRow("Table 9", 21, false)]
    [DataRow(null, 21, false)]
    public async Task TheStepAskingHowManyAreComing_SaysWhenTheChosenRoomIsTooSmall(string? room, int? children, bool warns) =>
        Assert.AreEqual(warns, (await RenderAsync(room, children, PartyPart.Child | PartyPart.Guests | PartyPart.Contact)).Contains(Small, StringComparison.OrdinalIgnoreCase));

    [TestMethod]
    public async Task TheDetailsStep_SaysItToo_BecauseTheDiaryCanStillChangeTheRoom() =>
        Assert.Contains(Small, await RenderAsync("Den", 21, PartyPart.Food | PartyPart.Allergies));

    [TestMethod]
    public async Task AFormWithTheRoomsOnItToo_SaysItOnlyOnTheRoom()
    {
        string html = await RenderAsync("Den", 21, PartyPart.Guests | PartyPart.Room);

        Assert.AreEqual(1, html.ToLowerInvariant().Split(Small).Length - 1);
    }

    private static PartyRoom Room(string name, int? holds) => new()
    {
        LocationId = ApplicationDbContext.SeedIpswichLocationId,
        Name = name,
        MaxChildren = holds
    };

    private static async Task<string> RenderAsync(string? room, int? children, PartyPart parts)
    {
        PartyDraft draft = PartyDraft.New(ApplicationDbContext.SeedIpswichLocationId, null, null, null);
        draft.ChooseRoom(room);
        draft.Children = children;

        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());

        return WebUtility.HtmlDecode(await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<PartyForm>(ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(PartyForm.Scope)] = SchedulingTestHelpers.AdminScope,
            [nameof(PartyForm.Draft)] = draft,
            [nameof(PartyForm.Parts)] = parts
        }))).ToHtmlString()));
    }
}
