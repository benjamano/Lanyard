using Lanyard.App.Components.Parties.Diary;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lanyard.Tests.Integration;

[TestClass]
public class PartyFormAllergyTests
{
    private static CustomWebApplicationFactory _factory = null!;

    [ClassInitialize]
    public static void Start(TestContext _)
    {
        _factory = new CustomWebApplicationFactory();
        _factory.CreateClient();
    }

    [ClassCleanup]
    public static void Stop() => _factory.Dispose();

    [TestMethod]
    [DataRow(null)]
    [DataRow(PrivateHireKind.PlayOnly)]
    [DataRow(PrivateHireKind.LaserTagAndPlay)]
    public async Task TheAllergyBox_IsOnEveryBooking_WithOrWithoutAny(PrivateHireKind? hire)
    {
        PartyDraft draft = PartyDraft.New(ApplicationDbContext.SeedIpswichLocationId, null, null, null);
        draft.HireKind = hire;

        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());

        string html = await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<PartyForm>(ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(PartyForm.Scope)] = SchedulingTestHelpers.AdminScope,
            [nameof(PartyForm.Draft)] = draft,
            [nameof(PartyForm.Parts)] = PartyPart.Allergies | PartyPart.Notes
        }))).ToHtmlString());

        Assert.Contains("Allergies or dietary needs", html);
        Assert.Contains("Other notes", html);
    }
}
