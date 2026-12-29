using System.Net;
using Lanyard.Application.Services.BookingImport;
using Lanyard.Infrastructure.DTO;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.BookingImport;

// Reading who is booked into sessions, against a made-up Just Step Online.
[TestClass]
public class JustStepSessionsTests
{
    private static readonly DateOnly Friday = new(2027, 3, 5);
    private static readonly DateOnly Saturday = new(2027, 3, 6);
    private const string Play = "School Holidays and Weekends @ Riverside";

    private sealed record Booking(string Ref, DateOnly Day, string Time, string Event, string Phone, int Children, int Adults, string Paid);

    // Counts what it's asked for, and answers from _bookings and _desk.
    private sealed class Site : HttpMessageHandler
    {
        public List<Booking> Bookings { get; } = [];
        public Dictionary<DateOnly, string> Desk { get; } = [];
        public List<string> Asked { get; } = [];
        public string? Tickets { get; set; }
        public string? Daily { get; set; }
        public bool DailyBreaks { get; set; }
        public string Home { get; set; } = """<a href="https://juststeponline.com/admin/desk/aaa?x=1">Parties</a><a href="/admin/desk/bbb">Tickets</a><a href="https://elsewhere.example/admin/desk/ccc">No</a>""";
        public string Options { get; set; } = $"<option>Ticket Selling-{Play}</option><option>Ticket Selling-Disney Disco</option><option>Ticket Selling-School</option>";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            string form = request.Content is null ? string.Empty : Uri.UnescapeDataString(await request.Content.ReadAsStringAsync(cancellationToken));
            Dictionary<string, string> fields = form.Split('&').Select(x => x.Split('=')).Where(x => x.Length == 2).ToDictionary(x => x[0], x => x[1]);
            Asked.Add($"{request.Method} {request.RequestUri.PathAndQuery} {fields.GetValueOrDefault("report_type")} {fields.GetValueOrDefault("fromdate")}".Trim());

            if (path == "/admin/login" && request.Method == HttpMethod.Post)
            {
                HttpResponseMessage redirect = new(HttpStatusCode.Found) { Content = new StringContent(string.Empty) };
                redirect.Headers.Location = new Uri("https://juststeponline.com/admin");
                return redirect;
            }

            // As on the real one, which only has its home page at the address with the slash.
            if (path == "/admin")
            {
                return new(HttpStatusCode.MovedPermanently) { Content = new StringContent("Moved") };
            }

            return Html(path switch
            {
                "/admin/login" => """<input name="_token" value="t">""",
                "/admin/" => Home,
                "/admin/other-booking-reports" => $"<script>TOKEN = 'abc'</script><select id=\"event_id\"><option>All</option>{Options}</select>",
                "/admin/other-booking-report-list" when fields["report_type"] == "3" => Tickets ?? TicketReport(),
                "/admin/other-booking-report-list" when DailyBreaks => throw new HttpRequestException("Dropped"),
                "/admin/other-booking-report-list" => Daily ?? DailyReport(Day(fields["fromdate"]), Day(fields["todate"])),
                "/admin/desk/aaa/day" => """{"ok":true,"items":[{"name":"Play Party","data":{"time_slots":[{"start_time":"10:00AM","end_time":"01:30PM","max_bookings_allowed":1}]}}]}""",
                "/admin/desk/bbb/day" => Desk.GetValueOrDefault(DateOnly.Parse(request.RequestUri.Query["?date=".Length..]), """{"ok":true,"items":[]}"""),
                _ => throw new InvalidOperationException(path)
            });
        }

        private static DateOnly Day(string value) => DateOnly.ParseExact(value, "dd-MM-yyyy");
        private static HttpResponseMessage Html(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
        private static string Row(params object[] cells) => $"<tr>{string.Concat(cells.Select(x => $"<td>{x}</td>"))}</tr>";

        private string TicketReport() => "<table>"
            + Row("Event Ref", "Event Time", "Contact", "Tel No", "Event Type / Comments", "No.Of children", "Total Due", "Discount", "Paid", "Balance Due", "Book Type")
            + string.Concat(Bookings.GroupBy(x => x.Day).OrderBy(x => x.Key).Select(g => $"<tr><td colspan=\"11\">{g.Key:dddd   dd-MM-yyyy}</td></tr>"
                + string.Concat(g.Select(x => Row(x.Ref, x.Time, "Alex Carter", x.Phone, $"/ {x.Event}", x.Children, "99.00", "0.00", x.Paid, "0.00", "Confirmed")))
                + Row($"Totals for {g.Key:dddd dd-MM-yyyy}", g.Sum(x => x.Children), "0.00", "10", "0", "")))
            + "</table>";

        // Only its first day is given, as on the real one.
        private string DailyReport(DateOnly from, DateOnly to) => "<table>"
            + Row($"{from:dd-MM-yyyy}", "Table Number", "Name", "Telephone", "Adults", "Children", "Address", "", "")
            + string.Concat(Bookings.Where(x => x.Day >= from && x.Day <= to).Reverse().Select(x => Row(x.Time, "", "Alex Carter", x.Phone, x.Adults, x.Children, "1 High Street", "", "")))
            + "</table>";
    }

    private readonly Site _site = new();
    private readonly List<string> _log = [];
    private readonly JustStepVisit _visit = new("venue@example.com", "pw");

    private sealed class ListLogger(List<string> lines) : ILogger<JustStepClient>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => lines.Add(formatter(state, exception) + exception);
    }

    private Task<Result<ExternalSessionsDto>> FetchAsync(params DateOnly[] placesDays)
    {
        Mock<IHttpClientFactory> factory = new();
        factory.Setup(f => f.CreateClient(JustStepClient.HttpClientName)).Returns(() => new HttpClient(_site, disposeHandler: false));
        return new JustStepClient(factory.Object, new ListLogger(_log)).FetchSessionsAsync(_visit, Friday, Saturday, placesDays);
    }

    private async Task<IReadOnlyList<ExternalSessionDto>> SessionsAsync(params DateOnly[] placesDays)
    {
        Result<ExternalSessionsDto> result = await FetchAsync(placesDays);
        Assert.IsTrue(result.IsSuccess, result.Error);
        return result.Data!.Sessions;
    }

    private void Book(string reference, DateOnly day, string time = "10:00AM - 01:30PM", string name = Play, string phone = "07700 900001", int children = 2, int adults = 1, string paid = "10.00") =>
        _site.Bookings.Add(new Booking(reference, day, time, name, phone, children, adults, paid));

    private static string Slot(string name, string start, string end, int places) =>
        $$$"""{"name":"{{{name}}}","state":"free","data":{"time_slots":[{"start_time":"{{{start}}}","end_time":"{{{end}}}","max_bookings_allowed":{{{places}}},"current_bookings":0}]}}""";

    [TestMethod]
    public async Task Bookings_AreAddedUpBySession()
    {
        Book("1", Friday, children: 2, adults: 1);
        Book("2", Friday, children: 3, adults: 2, phone: "07700 900002");
        Book("3", Friday, "07:00PM - 08:30PM", "Disney Disco", children: 1, adults: 1);
        Book("4", Saturday, children: 4, adults: 3);

        CollectionAssert.AreEquivalent(new ExternalSessionDto[]
        {
            new(Play, Friday, new(10, 0), new(13, 30), 2, 5, 3, null, 20),
            new("Disney Disco", Friday, new(19, 0), new(20, 30), 1, 1, 1, null, 10),
            new(Play, Saturday, new(10, 0), new(13, 30), 1, 4, 3, null, 10)
        }, (await SessionsAsync()).ToList());
    }

    // What was paid, not what was due. One that can't be read would make the total too low, so there's none.
    [TestMethod]
    [DataRow("£1,012.50", "1022.50")]
    [DataRow("0.00", "10")]
    [DataRow("", null)]
    public async Task Takings_AreWhatWasPaid(string paid, string? expected)
    {
        Book("1", Friday);
        Book("2", Friday, paid: paid);

        Assert.AreEqual(expected is null ? null : decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), (await SessionsAsync()).Single().Takings);
    }

    // A booking's own cell can end in something the customer typed.
    [TestMethod]
    public async Task Names_OnlyComeFromTheVenuesListOfEvents()
    {
        Book("1", Friday, name: $"{Play} / Robin Carter has a nut allergy");
        Book("2", Saturday, name: "Robin Carter has a nut allergy");
        Book("3", Saturday, name: "Schooling Robin Carter");

        Result<ExternalSessionsDto> result = await FetchAsync();

        CollectionAssert.AreEquivalent(new[] { Play, JustStepSessionParser.UnlistedEvent }, result.Data!.Sessions.Select(x => x.Name).Distinct().ToList());
        string everything = string.Join(" ", result.Data.Sessions) + result.Data + string.Join(" ", _log);

        foreach (string personal in new[] { "Robin", "Carter", "allergy", "07700", "900001", "High Street" })
        {
            Assert.IsFalse(everything.Contains(personal, StringComparison.OrdinalIgnoreCase), personal);
        }
    }

    // The same phone, time and children on two days leaves the longer report in doubt, so each day is asked for.
    [TestMethod]
    public async Task Adults_InDoubt_AreSettledByAskingForTheDay()
    {
        Book("1", Friday, adults: 1);
        Book("2", Saturday, adults: 4);

        IReadOnlyList<ExternalSessionDto> sessions = await SessionsAsync();

        Assert.AreEqual(1, sessions.Single(x => x.Date == Friday).Adults);
        Assert.AreEqual(4, sessions.Single(x => x.Date == Saturday).Adults);
        Assert.AreEqual(3, _site.Asked.Count(x => x.StartsWith("POST /admin/other-booking-report-list 1")));
    }

    [TestMethod]
    public async Task Adults_NoDoubt_AsksOnce()
    {
        Book("1", Friday, adults: 1);
        Book("2", Saturday, adults: 1);

        Assert.AreEqual(2, (await SessionsAsync()).Sum(x => x.Adults));
        Assert.AreEqual(1, _site.Asked.Count(x => x.StartsWith("POST /admin/other-booking-report-list 1")));
    }

    [TestMethod]
    public async Task Adults_DailyReportChanged_AreLeftUnknownRatherThanNone()
    {
        Book("1", Friday);
        _site.Daily = "<h1>Our new reports</h1>";

        ExternalSessionDto session = (await SessionsAsync()).Single();

        Assert.IsNull(session.Adults);
        Assert.AreEqual(2, session.Children);
    }

    [TestMethod]
    public async Task Adults_DailyReportDropped_StillCountsBookings()
    {
        Book("1", Friday);
        _site.DailyBreaks = true;

        ExternalSessionDto session = (await SessionsAsync()).Single();

        Assert.AreEqual((1, 2, (int?)null), (session.Bookings, session.Children, session.Adults));
    }

    // Counting these days as read would say nothing is on sale, and hide sessions that are.
    [TestMethod]
    public async Task Places_NoDeskToAsk_CountsNoDayAsRead()
    {
        Book("1", Friday);
        _site.Home = "<h1>Our new home page</h1>";

        Assert.AreEqual(0, (await FetchAsync(Friday, Saturday)).Data!.PlacesDays.Count);
    }

    [TestMethod]
    public async Task Places_GoBesideTheirSession_AndOneNobodyBookedCounts()
    {
        Book("1", Friday);
        _site.Desk[Friday] = $$"""{"ok":true,"items":[{{Slot(Play, "10:00AM", "01:30PM", 300)}},{{Slot("Disney Disco", "07:00PM", "08:30PM", 120)}},{"name":"School","state":"off"}]}""";

        Result<ExternalSessionsDto> result = await FetchAsync(Friday, Saturday);

        Assert.AreEqual(300, result.Data!.Sessions.Single(x => x.Name == Play).Places);
        Assert.AreEqual(new ExternalSessionDto("Disney Disco", Friday, new(19, 0), new(20, 30), 0, 0, 0, 120, 0), result.Data.Sessions.Single(x => x.Name == "Disney Disco"));
        CollectionAssert.AreEquivalent(new[] { Friday, Saturday }, result.Data.PlacesDays.ToList());
        Assert.IsFalse(_site.Asked.Any(x => x.Contains("ccc")), "Only their own site is asked.");
        Assert.AreEqual(1, _site.Asked.Count(x => x.Contains("/desk/aaa/")), "The parties desk isn't asked again.");
        Assert.IsTrue(_site.Asked.FindLastIndex(x => x.Contains("/desk/")) < _site.Asked.FindIndex(x => x.Contains("report-list 1 ")),
            "Places are read before the adults are settled, which can use up the time.");
    }

    [TestMethod]
    [DataRow("""{"ok":false}""")]
    [DataRow("<h1>Not found</h1>")]
    [DataRow("""{"ok":true,"items":[{"name":3,"data":[]}, 7]}""")]
    public async Task Places_DeskAnswersSomethingElse_StillCountsBookings(string answer)
    {
        Book("1", Friday);
        _site.Desk[Friday] = answer;

        ExternalSessionDto session = (await SessionsAsync(Friday)).Single();

        Assert.AreEqual(1, session.Bookings);
        Assert.IsNull(session.Places);
    }

    [TestMethod]
    [DataRow("<h1>Our new reports</h1>")]
    [DataRow("")]
    public async Task TicketReport_NotAsExpected_Fails(string page)
    {
        _site.Tickets = page;

        Assert.IsFalse((await FetchAsync()).IsSuccess);
    }

    // Cut off before the day's totals, so the day may have more bookings than were read.
    [TestMethod]
    public async Task TicketReport_CutOffPartway_Fails()
    {
        Book("1", Friday);
        string full = await new HttpClient(_site, false).PostAsync("https://juststeponline.com/admin/other-booking-report-list",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["report_type"] = "3" })).Result.Content.ReadAsStringAsync();
        _site.Tickets = full[..full.IndexOf("<tr><td>Totals")];

        Assert.AreEqual(JustStepClient.SessionsChangedMessage, (await FetchAsync()).Error);
    }

    [TestMethod]
    public async Task EventList_Gone_Fails()
    {
        Book("1", Friday);
        _site.Options = string.Empty;

        Assert.AreEqual(JustStepClient.SessionsChangedMessage, (await FetchAsync()).Error);
    }

    [TestMethod]
    public async Task NoBookings_IsNotAFailure()
    {
        Assert.AreEqual(0, (await SessionsAsync()).Count);
    }

    [TestMethod]
    public async Task ReferenceListedTwice_CountsOnce_AndOneWithoutATimeIsReported()
    {
        Book("1", Friday);
        Book("1", Friday);
        Book("2", Friday, "All day");

        Result<ExternalSessionsDto> result = await FetchAsync();

        Assert.AreEqual(1, result.Data!.Sessions.Single().Bookings);
        Assert.AreEqual(1, result.Data.Unread);
    }

    [TestMethod]
    public async Task OneVisit_SignsInOnce()
    {
        await FetchAsync();
        await FetchAsync();

        Assert.AreEqual(1, _site.Asked.Count(x => x.StartsWith("POST /admin/login")));
    }
}
