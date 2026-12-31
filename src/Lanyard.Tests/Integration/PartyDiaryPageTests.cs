using System.Globalization;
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

    // At least a week ahead: a day that's over has no free spaces, and today is drawn differently.
    private static readonly DateOnly Saturday = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(13 - (int)DateTime.UtcNow.DayOfWeek);
    private static readonly DateOnly Sunday = Saturday.AddDays(1);
    private static readonly string SaturdayText = Saturday.ToString("yyyy-MM-dd");
    private static readonly string SundayText = Sunday.ToString("yyyy-MM-dd");

    [TestMethod]
    public async Task FreeSpaces_AreForTheDayShown_WhileTheNextOneLoads()
    {
        TaskCompletionSource loads = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using WebApplicationFactory<Program> app = App($"manage/parties?date={SaturdayText}", loads);
        await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
        (HtmlRootComponent root, _) = await ShowAsync(renderer, booking: false);
        CollectionAssert.AreEqual(new[] { SaturdayText }, await GapDatesAsync(renderer, root));
        Assert.AreEqual(Long(Saturday), await HeadingAsync(renderer, root));

        await renderer.Dispatcher.InvokeAsync(() => scope.ServiceProvider.GetRequiredService<NavigationManager>().NavigateTo($"/manage/parties?date={SundayText}"));
        CollectionAssert.AreEqual(new[] { SaturdayText }, await GapDatesAsync(renderer, root));
        Assert.AreEqual(Long(Saturday), await HeadingAsync(renderer, root), "The heading is for the parties under it.");

        loads.SetResult();

        for (int i = 0; i < 100 && !(await GapDatesAsync(renderer, root)).Contains(SundayText); i++)
        {
            await Task.Delay(20);
        }

        CollectionAssert.AreEqual(new[] { SundayText }, await GapDatesAsync(renderer, root));
        Assert.AreEqual(Long(Sunday), await HeadingAsync(renderer, root));
    }

    [TestMethod]
    public async Task PressingNextQuickly_LandsOnTheLastDayAskedFor_AndShowsItsLoadingIfThatIsSlow()
    {
        TaskCompletionSource loads = new(TaskCreationOptions.RunContinuationsAsynchronously);
        HeldMoment moment = new();
        await using WebApplicationFactory<Program> app = App($"manage/parties?date={SaturdayText}", loads, moment: moment);
        await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
        (HtmlRootComponent root, PartyDiary page) = await ShowAsync(renderer, booking: false);
        Task NextAsync() => renderer.Dispatcher.InvokeAsync(() => ((EventCallback)Private("Step").Invoke(page, [1])!).InvokeAsync());

        await NextAsync();
        await NextAsync();
        Assert.AreEqual(Long(Saturday), await HeadingAsync(renderer, root));
        CollectionAssert.AreEqual(new[] { SaturdayText }, await GapDatesAsync(renderer, root));

        // Longer than a moment since the first press, with nothing loaded yet.
        moment.Pass();
        await UntilAsync(async () => (await HtmlAsync(renderer, root)).Contains("ly-skeleton"));
        Assert.AreEqual(Long(Saturday.AddDays(2)), await HeadingAsync(renderer, root));
        Assert.IsEmpty(await GapDatesAsync(renderer, root));

        await NextAsync();
        Assert.AreEqual(Long(Saturday.AddDays(3)), await HeadingAsync(renderer, root));
        Assert.IsEmpty(await GapDatesAsync(renderer, root), "The day left behind doesn't come back.");

        loads.SetResult();
        string last = Saturday.AddDays(3).ToString("yyyy-MM-dd");
        await UntilAsync(async () => (await GapDatesAsync(renderer, root)).Contains(last));
        CollectionAssert.AreEqual(new[] { last }, await GapDatesAsync(renderer, root));
        Assert.AreEqual(Long(Saturday.AddDays(3)), await HeadingAsync(renderer, root));

        // Nothing is loading any more, so there's nothing to say.
        moment.Pass();
        await Task.Delay(50);
        Assert.IsFalse((await HtmlAsync(renderer, root)).Contains("ly-skeleton"));
    }

    [TestMethod]
    public async Task TheWeeksHeading_ChangesWithItsParties()
    {
        TaskCompletionSource loads = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using WebApplicationFactory<Program> app = App($"manage/parties?view=week&date={SaturdayText}", loads);
        await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
        (HtmlRootComponent root, PartyDiary page) = await ShowAsync(renderer, booking: false);
        string first = await HeadingAsync(renderer, root);

        await renderer.Dispatcher.InvokeAsync(() => ((EventCallback)Private("Step").Invoke(page, [1])!).InvokeAsync());
        Assert.AreEqual(first, await HeadingAsync(renderer, root));

        loads.SetResult();
        await UntilAsync(async () => await HeadingAsync(renderer, root) != first);
    }

    [TestMethod]
    public async Task ASpaceChosenForABooking_IsOnTheDayShown_WhileTheNextOneLoads()
    {
        TaskCompletionSource loads = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using WebApplicationFactory<Program> app = App($"manage/parties/new?date={SaturdayText}", loads);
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

    [TestMethod]
    public async Task APartyOpened_ShowsOnTheDayShown_WhileTheNextOneLoads()
    {
        TaskCompletionSource loads = new(TaskCreationOptions.RunContinuationsAsynchronously);
        WhatsOnItem party = SaturdayParty();
        await using WebApplicationFactory<Program> app = App($"manage/parties?date={SaturdayText}", loads, party);
        await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
        (HtmlRootComponent root, PartyDiary page) = await ShowAsync(renderer, booking: false);
        await renderer.Dispatcher.InvokeAsync(() => scope.ServiceProvider.GetRequiredService<NavigationManager>().NavigateTo($"/manage/parties?date={SundayText}"));

        string html = await renderer.Dispatcher.InvokeAsync(() =>
        {
            Private("Open").Invoke(page, [party]);
            Private("StateHasChanged", typeof(ComponentBase)).Invoke(page, []);
            return root.ToHtmlString();
        });

        StringAssert.Contains(html, "<aside");
        loads.SetResult();
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Slow to load")]
    [DataRow(true, DisplayName = "Couldn't load")]
    public async Task APartyLeftOpen_Closes_WhenItsDayGoesFromTheScreen(bool fails)
    {
        TaskCompletionSource loads = new(TaskCreationOptions.RunContinuationsAsynchronously);
        HeldMoment moment = new();
        WhatsOnItem party = SaturdayParty();
        await using WebApplicationFactory<Program> app = App($"manage/parties?date={SaturdayText}", loads, party, moment, laterFails: fails);
        await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
        (HtmlRootComponent root, PartyDiary page) = await ShowAsync(renderer, booking: false);
        await renderer.Dispatcher.InvokeAsync(() => scope.ServiceProvider.GetRequiredService<NavigationManager>().NavigateTo($"/manage/parties?date={SundayText}"));
        await renderer.Dispatcher.InvokeAsync(() => Private("Open").Invoke(page, [party]));

        if (fails)
        {
            loads.SetResult();
        }
        else
        {
            moment.Pass();
        }

        await UntilAsync(async () => (await HtmlAsync(renderer, root)).Contains(fails ? "load parties" : "ly-skel-tr"));
        string html = await HtmlAsync(renderer, root);
        Assert.AreEqual(Long(Sunday), await HeadingAsync(renderer, root));
        Assert.IsFalse(html.Contains("<aside"), "Saturday's party is still open.");
        Assert.IsFalse(html.Contains("has-panel"));
        loads.TrySetResult();
    }

    // Moving it to another room loads the day again.
    [TestMethod]
    public async Task APartyLeftOpen_Stays_WhileItsOwnDayLoadsAgain()
    {
        TaskCompletionSource loads = new(TaskCreationOptions.RunContinuationsAsynchronously);
        HeldMoment moment = new();
        WhatsOnItem party = SaturdayParty();
        await using WebApplicationFactory<Program> app = App($"manage/parties?date={SaturdayText}", loads, party, moment, saturdayAgain: loads);
        await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
        (HtmlRootComponent root, PartyDiary page) = await ShowAsync(renderer, booking: false);
        Task again = Task.CompletedTask;
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            Private("Open").Invoke(page, [party]);
            again = (Task)Private("LoadAsync").Invoke(page, [])!;
        });

        moment.Pass();
        await UntilAsync(async () => (await HtmlAsync(renderer, root)).Contains("ly-skel-tr"));
        StringAssert.Contains(await HtmlAsync(renderer, root), "<aside");
        loads.SetResult();
        await again;
    }

    [TestMethod]
    public async Task ABookingGivenUp_LeavesTheDayShown_WhileTheNextOneLoads()
    {
        TaskCompletionSource loads = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using WebApplicationFactory<Program> app = App($"manage/parties/new?date={SaturdayText}&time=11:00", loads);
        await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
        (_, PartyDiary page) = await ShowAsync(renderer, booking: true);
        FieldInfo shown = typeof(PartyDiary).GetField("_day", BindingFlags.NonPublic | BindingFlags.Instance)!;
        FieldInfo draft = typeof(PartyDiary).GetField("_draft", BindingFlags.NonPublic | BindingFlags.Instance)!;
        int Drawn() => shown.GetValue(page) is PartyDiaryLayout.Day day ? day.Whole.Count + day.Columns.Sum(x => x.Blocks.Count) : -1;
        Assert.AreEqual(1, Drawn());

        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            Task stepping = (Task)Private("ShowAsync").Invoke(page, [Sunday])!;
            draft.SetValue(page, null);
            Private("BuildDay").Invoke(page, []);
            Assert.AreEqual(0, Drawn());

            loads.SetResult();
            await stepping;
        });
    }

    [TestMethod]
    public async Task ChangingTheForm_LeavesTheDayShown_WhileTheNextOneLoads()
    {
        TaskCompletionSource loads = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using WebApplicationFactory<Program> app = App($"manage/parties/new?date={SaturdayText}", loads);
        await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
        (_, PartyDiary page) = await ShowAsync(renderer, booking: true);
        FieldInfo shown = typeof(PartyDiary).GetField("_day", BindingFlags.NonPublic | BindingFlags.Instance)!;

        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            Task stepping = (Task)Private("ShowAsync").Invoke(page, [Sunday])!;
            await (Task)Private("DraftChangedAsync").Invoke(page, [])!;
            Assert.AreEqual(Saturday, ((PartyDiaryLayout.Day?)shown.GetValue(page))?.Date);

            loads.SetResult();
            await stepping;
            Assert.AreEqual(Sunday, ((PartyDiaryLayout.Day?)shown.GetValue(page))?.Date);
        });
    }

    private static MethodInfo Private(string name, Type? on = null) => (on ?? typeof(PartyDiary)).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!;

    private static WhatsOnItem SaturdayParty()
    {
        DateTime start = DateTime.SpecifyKind(Saturday.ToDateTime(new TimeOnly(13, 0)), DateTimeKind.Utc);

        return new WhatsOnItem { Kind = WhatsOnKind.Party, Id = Guid.NewGuid(), Title = "A party", Href = "/manage/parties", StartUtc = start, EndUtc = start.AddHours(2) };
    }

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

    private static string Long(DateOnly date) => date.ToString("dddd d MMMM yyyy", CultureInfo.GetCultureInfo("en-GB"));

    private static async Task UntilAsync(Func<Task<bool>> happened)
    {
        for (int i = 0; i < 100 && !await happened(); i++)
        {
            await Task.Delay(20);
        }

        Assert.IsTrue(await happened());
    }

    private static Task<string> HtmlAsync(HtmlRenderer renderer, HtmlRootComponent root) => renderer.Dispatcher.InvokeAsync(root.ToHtmlString);

    private static async Task<string> HeadingAsync(HtmlRenderer renderer, HtmlRootComponent root) =>
        Regex.Match(await HtmlAsync(renderer, root), "ly-bar-period-long\"[^>]*>([^<]*)<").Groups[1].Value;

    private static async Task<string[]> GapDatesAsync(HtmlRenderer renderer, HtmlRootComponent root)
    {
        string html = await HtmlAsync(renderer, root);

        return [.. Regex.Matches(html, "class=\"pdg-gap\"[^>]*href=\"[^\"]*date=([0-9-]+)").Select(x => x.Groups[1].Value).Distinct()];
    }

    // Saturday and its week load at once, and anything later when the test says.
    private static WebApplicationFactory<Program> App(string address, TaskCompletionSource laterLoads, WhatsOnItem? party = null, HeldMoment? moment = null, bool laterFails = false, TaskCompletionSource? saturdayAgain = null)
    {
        LocationScope scope = SchedulingTestHelpers.AdminScope;
        Mock<ICurrentLocationContext> context = new();
        context.Setup(x => x.GetScopeAsync()).ReturnsAsync(Result<LocationScope>.Ok(scope));
        Mock<ICompanyLocationService> locations = new();
        locations.Setup(x => x.GetLocationsAsync()).ReturnsAsync(Result<List<Location>>.Ok([new Location { Id = LocationId, Name = "Ipswich", CompanyId = 1, IsActive = true }]));
        locations.Setup(x => x.GetUsersInLocationAsync(LocationId)).ReturnsAsync(Result<List<UserProfile>>.Ok([]));
        Mock<IPartyRoomService> rooms = new();
        rooms.Setup(x => x.GetRoomsAsync(It.IsAny<LocationScope>(), LocationId)).ReturnsAsync(Result<List<PartyRoom>>.Ok([new PartyRoom { LocationId = LocationId, Name = "Blue" }]));
        int saturdays = 0;
        Mock<IWhatsOnService> whatsOn = new();
        whatsOn.Setup(x => x.GetRangeAsync(It.IsAny<LocationScope>(), LocationId, It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<bool>()))
            .Returns(async (LocationScope _, int _, DateOnly from, DateOnly to, bool _) =>
            {
                if (from > Saturday)
                {
                    await laterLoads.Task;

                    if (laterFails)
                    {
                        return Result<WhatsOnRange>.Fail("No connection");
                    }
                }
                else if (++saturdays > 1 && saturdayAgain is not null)
                {
                    await saturdayAgain.Task;
                }

                return Result<WhatsOnRange>.Ok(new WhatsOnRange(LocationId, from, to, [new WhatsOnDay(from, from == Saturday && party is not null ? [party] : [], [], WhatsOnTotals.Empty)], []));
            });

        return new CustomWebApplicationFactory().WithWebHostBuilder(host => host.ConfigureTestServices(services =>
        {
            services.AddScoped(_ => context.Object);
            services.AddScoped(_ => locations.Object);
            services.AddScoped(_ => rooms.Object);
            services.AddScoped(_ => whatsOn.Object);
            services.AddScoped(_ => Mock.Of<IBookingImportService>());
            services.AddSingleton<TimeProvider>(moment ?? new HeldMoment());
            services.AddScoped<NavigationManager>(_ => new Address(address));
        }));
    }

    // The moment a day is given to load before the page says it's loading, over only when the test says.
    private sealed class HeldMoment : TimeProvider
    {
        private readonly List<Action> _waits = [];

        public void Pass()
        {
            Action[] over;

            lock (_waits)
            {
                over = [.. _waits];
                _waits.Clear();
            }

            foreach (Action end in over)
            {
                end();
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != TimeSpan.FromMilliseconds(500))
            {
                return base.CreateTimer(callback, state, dueTime, period);
            }

            lock (_waits)
            {
                _waits.Add(() => callback(state));
            }

            return base.CreateTimer(_ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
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
