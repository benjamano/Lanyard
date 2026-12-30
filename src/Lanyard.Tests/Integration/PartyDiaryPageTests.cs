using System.Reflection;
using System.Text.RegularExpressions;
using Lanyard.App.Components.Parties.Diary;
using Lanyard.App.Components.Layout;
using Lanyard.Application.Services.BookingImport;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Parties;
using Lanyard.Application.Services.WhatsOn;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.WhatsOn;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Integration;

// The day before stays on screen while the next one loads, and can be used until it has.
[TestClass]
public class PartyDiaryPageTests
{
    private const int LocationId = 1;
    private static readonly DateOnly Saturday = new(2027, 2, 6);
    private static readonly DateOnly Sunday = new(2027, 2, 7);

    [TestMethod]
    public async Task FreeSpaces_AreForTheDayShown_WhileTheNextOneLoads()
    {
        TaskCompletionSource loads = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using WebApplicationFactory<Program> app = App("manage/parties?date=2027-02-06", loads);
        await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
        (HtmlRootComponent root, _) = await ShowAsync(renderer, booking: false);
        CollectionAssert.AreEqual(new[] { "2027-02-06" }, await GapDatesAsync(renderer, root));

        await renderer.Dispatcher.InvokeAsync(() => scope.ServiceProvider.GetRequiredService<NavigationManager>().NavigateTo("/manage/parties?date=2027-02-07"));
        CollectionAssert.AreEqual(new[] { "2027-02-06" }, await GapDatesAsync(renderer, root));

        loads.SetResult();

        for (int i = 0; i < 100 && !(await GapDatesAsync(renderer, root)).Contains("2027-02-07"); i++)
        {
            await Task.Delay(20);
        }

        CollectionAssert.AreEqual(new[] { "2027-02-07" }, await GapDatesAsync(renderer, root));
    }

    [TestMethod]
    public async Task ASpaceChosenForABooking_IsOnTheDayShown_WhileTheNextOneLoads()
    {
        TaskCompletionSource loads = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using WebApplicationFactory<Program> app = App("manage/parties/new?date=2027-02-06", loads);
        await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
        (_, PartyDiary page) = await ShowAsync(renderer, booking: true);

        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            Task stepping = (Task)Private("ShowAsync").Invoke(page, [Sunday])!;

            if (Private("UseGap").Invoke(page, [((string?)"Blue", 11 * 60)]) is Task using_)
            {
                await using_;
            }

            loads.SetResult();
            await stepping;
        });

        PartyDraft draft = (PartyDraft)typeof(PartyDiary).GetField("_draft", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(page)!;
        PartyDiaryLayout.Day day = (PartyDiaryLayout.Day)typeof(PartyDiary).GetField("_day", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(page)!;
        Assert.AreEqual(Saturday, draft.Date);
        Assert.AreEqual("Blue", draft.Room);
        Assert.AreEqual(Saturday, day.Date);
    }

    private static MethodInfo Private(string name) => typeof(PartyDiary).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!;

    private static async Task<(HtmlRootComponent Root, PartyDiary Page)> ShowAsync(HtmlRenderer renderer, bool booking)
    {
        PartyDiary? page = null;
        RenderFragment content = builder =>
        {
            builder.OpenComponent<PartyDiary>(0);
            builder.AddComponentParameter(1, nameof(PartyDiary.Booking), booking);
            builder.AddComponentReferenceCapture(2, x => page = (PartyDiary)x);
            builder.CloseComponent();
        };

        HtmlRootComponent root = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<CascadingValue<UiPreference>>(ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(CascadingValue<UiPreference>.Value)] = new UiPreference(true),
            [nameof(CascadingValue<UiPreference>.ChildContent)] = content
        })));

        return (root, page!);
    }

    private static async Task<string[]> GapDatesAsync(HtmlRenderer renderer, HtmlRootComponent root)
    {
        string html = await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);

        return [.. Regex.Matches(html, "class=\"pdg-gap\"[^>]*href=\"[^\"]*date=([0-9-]+)").Select(x => x.Groups[1].Value).Distinct()];
    }

    // Saturday loads at once and Sunday when the test says.
    private static WebApplicationFactory<Program> App(string address, TaskCompletionSource sundayLoads)
    {
        LocationScope scope = SchedulingTestHelpers.AdminScope;
        Mock<ICurrentLocationContext> context = new();
        context.Setup(x => x.GetScopeAsync()).ReturnsAsync(Result<LocationScope>.Ok(scope));
        Mock<ICompanyLocationService> locations = new();
        locations.Setup(x => x.GetLocationsAsync()).ReturnsAsync(Result<List<Location>>.Ok([new Location { Id = LocationId, Name = "Ipswich", CompanyId = 1, IsActive = true }]));
        locations.Setup(x => x.GetUsersInLocationAsync(LocationId)).ReturnsAsync(Result<List<UserProfile>>.Ok([]));
        Mock<IPartyRoomService> rooms = new();
        rooms.Setup(x => x.GetRoomsAsync(It.IsAny<LocationScope>(), LocationId)).ReturnsAsync(Result<List<PartyRoom>>.Ok([new PartyRoom { LocationId = LocationId, Name = "Blue" }]));
        Mock<IWhatsOnService> whatsOn = new();
        whatsOn.Setup(x => x.GetRangeAsync(It.IsAny<LocationScope>(), LocationId, It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<bool>()))
            .Returns(async (LocationScope _, int _, DateOnly from, DateOnly to, bool _) =>
            {
                if (from == Sunday)
                {
                    await sundayLoads.Task;
                }

                return Result<WhatsOnRange>.Ok(new WhatsOnRange(LocationId, from, to, [new WhatsOnDay(from, [], [], WhatsOnTotals.Empty)], []));
            });

        return new CustomWebApplicationFactory().WithWebHostBuilder(host => host.ConfigureTestServices(services =>
        {
            services.AddScoped(_ => context.Object);
            services.AddScoped(_ => locations.Object);
            services.AddScoped(_ => rooms.Object);
            services.AddScoped(_ => whatsOn.Object);
            services.AddScoped(_ => Mock.Of<IBookingImportService>());
            services.AddScoped<NavigationManager>(_ => new Address(address));
        }));
    }

    private sealed class Address : NavigationManager
    {
        public Address(string start) => Initialize("http://localhost/", $"http://localhost/{start}");

        protected override void NavigateToCore(string uri, NavigationOptions options)
        {
            Uri = ToAbsoluteUri(uri).ToString();
            NotifyLocationChanged(isInterceptedLink: false);
        }
    }
}
