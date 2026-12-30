using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Lanyard.Infrastructure.DTO;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.BookingImport;

// Signs in to Just Step Online and reads its booking report by driving the same requests a browser
// makes: the Laravel login form (CSRF token + session cookie), then the report's AJAX endpoint.
//
// Cookies and redirects are handled by hand (the named client turns both off) so each call is a
// self-contained session and one location's sign-in can't leak into another's.
public sealed partial class JustStepClient(IHttpClientFactory httpClientFactory, ILogger<JustStepClient> logger) : IJustStepClient
{
    public const string HttpClientName = "juststep";

    private const string BaseUrl = "https://juststeponline.com";
    private const string LoginPath = "/admin/login";
    private const string ReportPagePath = "/admin/booking-reports";
    private const string ReportDataPath = "/admin/booking-report-list";
    private const string TicketPagePath = "/admin/other-booking-reports";
    private const string TicketDataPath = "/admin/other-booking-report-list";
    // Without the slash it only forwards here, and redirects aren't followed.
    private const string HomePath = "/admin/";

    // Shown when Just Step turns down the email/password. The import records these runs as
    // Login failed, so it matches on this exact text rather than a loose substring.
    public const string RejectedSignInMessage = "Just Step Online rejected those sign-in details.";

    // Shown when Just Step accepts the password but holds the account on its "Verify your email
    // address" page until someone opens the confirmation link it emails.
    public const string EmailVerificationMessage =
        "Just Step Online wants this account's email address verified before it shows bookings. Sign in to Just Step Online, send the confirmation link, open it from that inbox, then press Run now.";

    public const string ReportChangedMessage =
        "Just Step Online's booking report looked different than expected, so nothing was imported.";

    public const string SessionsChangedMessage =
        "Just Step Online's ticket report looked different than expected, so no sessions were changed.";

    public const string PageTooLongMessage =
        "Just Step Online sent a page that was too long to read in full, so nothing was imported.";

    public const int MaxResponseBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan OverallTimeout = TimeSpan.FromSeconds(45);

    // Several small pages, one after another.
    private static readonly TimeSpan SessionsTimeout = TimeSpan.FromMinutes(2);

    // How many single days are asked for when a longer report doesn't settle how many adults came.
    private const int MaxSingleDays = 31;

    public async Task<Result<bool>> TestLoginAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(OverallTimeout);

        try
        {
            HttpClient client = httpClientFactory.CreateClient(HttpClientName);
            Dictionary<string, string> cookies = [];
            Result<bool> login = await SignInAsync(client, cookies, username, password, timeout.Token);
            return login.IsSuccess ? Result<bool>.Ok(true) : Result<bool>.Fail(login.Error!);
        }
        catch (ResponseTooLongException)
        {
            return Result<bool>.Fail("Couldn't read Just Step Online's sign-in page.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Result<bool>.Fail("Just Step Online took too long to answer.");
        }
        catch (HttpRequestException ex)
        {
            logger.LogInformation("Just Step test login failed: {Error}", ex.Message);
            return Result<bool>.Fail("Couldn't reach Just Step Online. Check the connection and try again.");
        }
    }

    public Task<Result<IReadOnlyList<ExternalBookingDto>>> FetchBookingsAsync(
        JustStepVisit visit, DateOnly from, DateOnly to, bool withEmails, CancellationToken cancellationToken = default) =>
        ReadAsync<IReadOnlyList<ExternalBookingDto>>(visit, OverallTimeout, cancellationToken, async (client, timeout) =>
        {
            Result<Dictionary<string, string>> page = await OpenReportAsync(client, visit, ReportPagePath, null, timeout);
            if (page.Data is not { } headers)
            {
                return Result<IReadOnlyList<ExternalBookingDto>>.Fail(page.Error!);
            }

            Dictionary<string, string> form = ReportForm(from, to, "2", "2");
            Result<string> report = await PostReportAsync(client, visit, ReportDataPath, form, headers, "booking report", timeout);
            if (report.Data is not string reportHtml)
            {
                return Result<IReadOnlyList<ExternalBookingDto>>.Fail(report.Error!);
            }

            IReadOnlyList<ExternalBookingDto>? bookings = JustStepReportParser.Parse(reportHtml);
            if (bookings is null)
            {
                return Result<IReadOnlyList<ExternalBookingDto>>.Fail(ReportChangedMessage);
            }

            if (withEmails && bookings.Count > 0)
            {
                form["report_type"] = "3";
                IReadOnlyDictionary<string, string> emails = await FetchEmailsAsync(client, visit.Cookies, form, headers, timeout, cancellationToken);
                bookings = [.. bookings.Select(x => emails.TryGetValue(x.Ref, out string? email) ? x with { ContactEmail = email } : x)];
            }

            return Result<IReadOnlyList<ExternalBookingDto>>.Ok(bookings);
        });

    public Task<Result<IReadOnlyDictionary<string, DateTime>>> FetchBookedDatesAsync(
        JustStepVisit visit, DateOnly from, DateOnly to, CancellationToken cancellationToken = default) =>
        ReadAsync<IReadOnlyDictionary<string, DateTime>>(visit, OverallTimeout, cancellationToken, async (client, timeout) =>
        {
            Result<Dictionary<string, string>> page = await OpenReportAsync(client, visit, ReportPagePath, null, timeout);
            if (page.Data is not { } headers)
            {
                return Result<IReadOnlyDictionary<string, DateTime>>.Fail(page.Error!);
            }

            Result<string> report = await PostReportAsync(client, visit, ReportDataPath, ReportForm(from, to, "5", "2"), headers, "booked dates report", timeout);
            if (report.Data is not string html)
            {
                return Result<IReadOnlyDictionary<string, DateTime>>.Fail(report.Error!);
            }

            return JustStepReportParser.ParseBookedDates(html) is { } booked
                ? Result<IReadOnlyDictionary<string, DateTime>>.Ok(booked)
                : Result<IReadOnlyDictionary<string, DateTime>>.Fail("Just Step Online's booked dates report looked different than expected.");
        });

    public Task<Result<ExternalSessionsDto>> FetchSessionsAsync(
        JustStepVisit visit, DateOnly from, DateOnly to, IReadOnlyCollection<DateOnly> placesDays, CancellationToken cancellationToken = default) =>
        ReadAsync<ExternalSessionsDto>(visit, SessionsTimeout, cancellationToken, async (client, timeout) =>
        {
            IReadOnlyList<string> events = [];
            Result<Dictionary<string, string>> page = await OpenReportAsync(client, visit, TicketPagePath, x => events = JustStepSessionParser.ParseEvents(x), timeout);
            if (page.Data is not { } headers)
            {
                return Result<ExternalSessionsDto>.Fail(page.Error!);
            }

            Result<string> report = await PostReportAsync(client, visit, TicketDataPath, TicketForm(from, to, "3", "2"), headers, "ticket report", timeout);
            if (report.Data is not string html)
            {
                return Result<ExternalSessionsDto>.Fail(report.Error!);
            }

            // Bookings with no list of events to name them from means that page has changed.
            if (JustStepSessionParser.ParseTickets(html, events) is not { } tickets || (tickets.Count > 0 && events.Count == 0))
            {
                return Result<ExternalSessionsDto>.Fail(SessionsChangedMessage);
            }

            // Places first: they can't be read once the day has gone, and settling the adults can use up the time.
            Dictionary<DateOnly, IReadOnlyList<JustStepSessionParser.DeskSlot>> desk = placesDays.Count == 0 || events.Count == 0 ? []
                : await FetchPlacesAsync(client, visit, events, placesDays, timeout, cancellationToken);
            Dictionary<string, int> adults = tickets.Count == 0 ? [] : await FetchAdultsAsync(client, visit, headers, tickets, from, to, timeout, cancellationToken);

            return Result<ExternalSessionsDto>.Ok(JustStepSessionParser.Count(tickets, adults, desk));
        });

    // The daily report is the only one with adults, but it doesn't say which day each booking is for. The
    // ones that leaves in doubt are settled by asking for their day on its own. Bookings are worth counting
    // without it, so trouble here leaves the rest unknown rather than failing the import.
    private async Task<Dictionary<string, int>> FetchAdultsAsync(HttpClient client, JustStepVisit visit, Dictionary<string, string> headers,
        IReadOnlyList<JustStepSessionParser.Ticket> tickets, DateOnly from, DateOnly to, CancellationToken timeout, CancellationToken cancellationToken)
    {
        Dictionary<string, int> adults = [];

        try
        {
            adults = JustStepSessionParser.MatchAdults(tickets, await DailyAsync(from, to));
            List<DateOnly> unsettled = from == to ? []
                : [.. tickets.Where(x => !adults.ContainsKey(x.Ref)).Select(x => x.Date).Distinct().Order().Take(MaxSingleDays)];

            foreach (DateOnly day in unsettled)
            {
                foreach ((string reference, int count) in JustStepSessionParser.MatchAdults(tickets.Where(x => x.Date == day), await DailyAsync(day, day)))
                {
                    adults[reference] = count;
                }
            }
        }
        catch (Exception ex) when (ex is ResponseTooLongException or HttpRequestException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogInformation("Just Step daily report failed: {Error}", ex.Message);
        }

        int unknown = tickets.Count(x => !adults.ContainsKey(x.Ref));
        if (unknown > 0)
        {
            logger.LogWarning("Just Step's daily report didn't settle the adults on {Unknown} of {Tickets} ticket bookings", unknown, tickets.Count);
        }

        return adults;

        async Task<IReadOnlyList<JustStepSessionParser.DailyRow>> DailyAsync(DateOnly first, DateOnly last)
        {
            Result<string> daily = await PostReportAsync(client, visit, TicketDataPath, TicketForm(first, last, "1", "1"), headers, "daily report", timeout);
            return (daily.Data is string html ? JustStepSessionParser.ParseDaily(html) : null) ?? [];
        }
    }

    // How many places each session has. Bookings are worth counting without it, so trouble here never
    // fails the import: what was read before the trouble is kept.
    private async Task<Dictionary<DateOnly, IReadOnlyList<JustStepSessionParser.DeskSlot>>> FetchPlacesAsync(HttpClient client, JustStepVisit visit,
        IReadOnlyList<string> events, IReadOnlyCollection<DateOnly> days, CancellationToken timeout, CancellationToken cancellationToken)
    {
        Dictionary<DateOnly, IReadOnlyList<JustStepSessionParser.DeskSlot>> read = [];

        try
        {
            (string home, HttpStatusCode homeStatus, _) = await SendAsync(client, HttpMethod.Get, HomePath, visit.Cookies, null, null, timeout);
            IReadOnlyList<string> desks = homeStatus == HttpStatusCode.OK ? JustStepSessionParser.ParseDeskPaths(home, new Uri(BaseUrl)) : [];

            foreach (DateOnly day in days)
            {
                List<(string Desk, IReadOnlyList<JustStepSessionParser.DeskSlot> Slots)> answers = [];

                foreach (string desk in desks)
                {
                    (string json, HttpStatusCode status, _) = await SendAsync(client, HttpMethod.Get, $"{desk}/day?date={day:yyyy-MM-dd}", visit.Cookies, null,
                        new() { ["X-Requested-With"] = "XMLHttpRequest" }, timeout);

                    if (status == HttpStatusCode.OK && JustStepSessionParser.ParseDesk(json, events) is { } slots)
                    {
                        answers.Add((desk, slots));
                    }
                }

                // The other desk only sells parties, so it isn't asked again once this one is known.
                if (answers.FirstOrDefault(x => x.Slots.Count > 0) is { Desk: string tickets })
                {
                    desks = [tickets];
                }

                // With no desk to ask, the day hasn't been read, which isn't the same as nothing being on sale.
                if (answers.Count > 0 && (answers.Count == desks.Count || answers.Any(x => x.Slots.Count > 0)))
                {
                    read[day] = [.. answers.SelectMany(x => x.Slots)];
                }
            }
        }
        catch (Exception ex) when (ex is ResponseTooLongException or HttpRequestException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogInformation("Just Step booking desk failed: {Error}", ex.Message);
        }

        if (read.Values.All(x => x.Count == 0))
        {
            logger.LogWarning("Just Step's booking desk had no session places that could be read for {Days} day(s)", days.Count);
        }

        return read;
    }

    // Signs in unless this visit already has, then reads, with one time limit for the lot.
    private async Task<Result<T>> ReadAsync<T>(JustStepVisit visit, TimeSpan limit, CancellationToken cancellationToken, Func<HttpClient, CancellationToken, Task<Result<T>>> read)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);

        try
        {
            HttpClient client = httpClientFactory.CreateClient(HttpClientName);

            if (!visit.SignedIn)
            {
                Result<bool> login = await SignInAsync(client, visit.Cookies, visit.Username, visit.Password, timeout.Token);
                if (!login.IsSuccess)
                {
                    return Result<T>.Fail(login.Error!);
                }

                visit.SignedIn = true;
            }

            return await read(client, timeout.Token);
        }
        catch (ResponseTooLongException)
        {
            return Result<T>.Fail(PageTooLongMessage);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Result<T>.Fail("Just Step Online took too long to answer.");
        }
        catch (HttpRequestException ex)
        {
            logger.LogInformation("Just Step booking fetch failed: {Error}", ex.Message);
            return Result<T>.Fail("Couldn't reach Just Step Online. Check the connection and try again.");
        }
    }

    // Each report page carries the CSRF token its AJAX endpoint checks. Returns the headers to send there.
    private async Task<Result<Dictionary<string, string>>> OpenReportAsync(HttpClient client, JustStepVisit visit, string path, Action<string>? readPage, CancellationToken ct)
    {
        (string page, _, string? redirect) = await SendAsync(client, HttpMethod.Get, path, visit.Cookies, null, null, ct);

        // Checked before the token: the verify page has its own forms, so it carries a token too.
        if (IsEmailVerificationGate(redirect, page))
        {
            return Result<Dictionary<string, string>>.Fail(EmailVerificationMessage);
        }

        if (ExtractCsrfToken(page) is not string csrf)
        {
            return Result<Dictionary<string, string>>.Fail("Signed in, but Just Step Online's report page looked different than expected.");
        }

        readPage?.Invoke(page);

        return Result<Dictionary<string, string>>.Ok(new() { ["X-CSRF-TOKEN"] = csrf, ["X-Requested-With"] = "XMLHttpRequest" });
    }

    private async Task<Result<string>> PostReportAsync(HttpClient client, JustStepVisit visit, string path, Dictionary<string, string> form,
        Dictionary<string, string> headers, string name, CancellationToken ct)
    {
        (string html, HttpStatusCode status, string? redirect) = await SendAsync(client, HttpMethod.Post, path, visit.Cookies, form, headers, ct);

        if (IsEmailVerificationGate(redirect, html))
        {
            return Result<string>.Fail(EmailVerificationMessage);
        }

        return status != HttpStatusCode.OK || string.IsNullOrWhiteSpace(html)
            ? Result<string>.Fail($"Just Step Online's {name} returned {(int)status}.")
            : Result<string>.Ok(html);
    }

    private static Dictionary<string, string> ReportForm(DateOnly from, DateOnly to, string type, string isReport) => new()
    {
        ["fromdate"] = from.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture),
        ["todate"] = to.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture),
        ["report_type"] = type,
        ["is_report"] = isReport,
        ["report_by"] = "-1"
    };

    private static Dictionary<string, string> TicketForm(DateOnly from, DateOnly to, string type, string isReport) =>
        new(ReportForm(from, to, type, isReport)) { ["event_id"] = string.Empty, ["event_timeslot_id"] = string.Empty };

    // The parties are worth having without their emails, so trouble here never fails the import.
    private async Task<IReadOnlyDictionary<string, string>> FetchEmailsAsync(HttpClient client, Dictionary<string, string> cookies,
        Dictionary<string, string> form, Dictionary<string, string> headers, CancellationToken timeout, CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, string> emails = new Dictionary<string, string>();

        try
        {
            (string html, HttpStatusCode status, _) = await SendAsync(client, HttpMethod.Post, ReportDataPath, cookies, form, headers, timeout);

            if (status == HttpStatusCode.OK)
            {
                emails = JustStepReportParser.ParseEmails(html);
            }
        }
        catch (Exception ex) when (ex is ResponseTooLongException or HttpRequestException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogInformation("Just Step email report failed: {Error}", ex.Message);
        }

        if (emails.Count == 0)
        {
            logger.LogWarning("Just Step's report with contact emails had none that could be read, so parties were imported without them");
        }

        return emails;
    }

    // Gets the login form (for its CSRF field + cookies), posts the credentials, and checks the
    // redirect: success goes to /admin, a bad login bounces back to /admin/login.
    private async Task<Result<bool>> SignInAsync(HttpClient client, Dictionary<string, string> cookies, string username, string password, CancellationToken ct)
    {
        (string loginPage, HttpStatusCode pageStatus, _) = await SendAsync(client, HttpMethod.Get, LoginPath, cookies, null, null, ct);

        if (pageStatus is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            return Result<bool>.Fail("Just Step Online is blocking automated sign-in right now. Try again later.");
        }

        string? formToken = ExtractFormToken(loginPage);
        if (formToken is null)
        {
            return Result<bool>.Fail("Couldn't read Just Step Online's sign-in page.");
        }

        Dictionary<string, string> form = new()
        {
            ["_token"] = formToken,
            ["email"] = username,
            ["password"] = password
        };

        using HttpRequestMessage request = BuildRequest(HttpMethod.Post, LoginPath, cookies, form, null);
        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        CaptureCookies(response, cookies);

        if (response.StatusCode is HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.Redirect)
        {
            string location = response.Headers.Location?.ToString() ?? string.Empty;

            // Laravel bounces a failed login back to the login page; success goes to the dashboard,
            // or to the verify-email page when Just Step wants the address confirmed first.
            if (IsEmailVerificationGate(location, string.Empty))
            {
                return Result<bool>.Fail(EmailVerificationMessage);
            }

            return location.Contains("/login", StringComparison.OrdinalIgnoreCase)
                ? Result<bool>.Fail(RejectedSignInMessage)
                : Result<bool>.Ok(true);
        }

        // No redirect means the form came back with validation errors, i.e. a bad login.
        return Result<bool>.Fail(RejectedSignInMessage);
    }

    private async Task<(string Body, HttpStatusCode Status, string? Redirect)> SendAsync(
        HttpClient client, HttpMethod method, string path, Dictionary<string, string> cookies,
        Dictionary<string, string>? form, Dictionary<string, string>? headers, CancellationToken ct)
    {
        using HttpRequestMessage request = BuildRequest(method, path, cookies, form, headers);
        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        CaptureCookies(response, cookies);

        string body = await ReadLimitedAsync(response, ct);
        return (body, response.StatusCode, response.Headers.Location?.ToString());
    }

    private static HttpRequestMessage BuildRequest(HttpMethod method, string path, Dictionary<string, string> cookies,
        Dictionary<string, string>? form, Dictionary<string, string>? headers)
    {
        HttpRequestMessage request = new(method, BaseUrl + path);

        if (cookies.Count > 0)
        {
            request.Headers.Add("Cookie", string.Join("; ", cookies.Select(c => $"{c.Key}={c.Value}")));
        }

        if (headers is not null)
        {
            foreach ((string name, string value) in headers)
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }
        }

        if (form is not null)
        {
            request.Content = new FormUrlEncodedContent(form);
        }

        return request;
    }

    // Merges Set-Cookie values into the running cookie jar (name=value, dropping attributes).
    private static void CaptureCookies(HttpResponseMessage response, Dictionary<string, string> cookies)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? setCookies))
        {
            return;
        }

        foreach (string raw in setCookies)
        {
            string pair = raw.Split(';', 2)[0].Trim();
            int eq = pair.IndexOf('=');

            if (eq > 0)
            {
                cookies[pair[..eq]] = pair[(eq + 1)..];
            }
        }
    }

    private sealed class ResponseTooLongException() : Exception("Just Step Online's reply was too long to read.");

    private static async Task<string> ReadLimitedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using Stream stream = await response.Content.ReadAsStreamAsync(ct);
        using MemoryStream buffer = new();
        byte[] chunk = new byte[32 * 1024];
        int read;

        while ((read = await ReadAsync(stream, chunk, ct)) > 0)
        {
            // Never hand back part of a page: bookings past the cut would look cancelled.
            if (buffer.Length + read > MaxResponseBytes)
            {
                throw new ResponseTooLongException();
            }

            buffer.Write(chunk, 0, read);
        }

        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    // A connection dropped partway through a page throws an IOException, which nothing else here expects.
    private static async Task<int> ReadAsync(Stream stream, byte[] chunk, CancellationToken ct)
    {
        try
        {
            return await stream.ReadAsync(chunk, ct);
        }
        catch (IOException ex)
        {
            throw new HttpRequestException("The connection dropped partway through a page.", ex);
        }
    }

    // True when Just Step has sent us to its "Verify your email address" page instead of the page we
    // asked for: either a redirect to an email-verify URL, or that page's wording in the body. Other
    // "verify" pages (e.g. a two-step code) deliberately don't match, so they aren't mislabelled.
    public static bool IsEmailVerificationGate(string? redirect, string body)
    {
        if (!string.IsNullOrEmpty(redirect) && EmailVerifyPath().IsMatch(redirect))
        {
            return true;
        }

        return body.Contains("verify your email", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"verify[-_/]?email|email[-_/]?verif", RegexOptions.IgnoreCase)]
    private static partial Regex EmailVerifyPath();

    private static string? ExtractFormToken(string html)
    {
        Match match = FormToken().Match(html);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static string? ExtractCsrfToken(string html)
    {
        Match jsVar = CsrfJsVar().Match(html);
        if (jsVar.Success)
        {
            return jsVar.Groups[1].Value;
        }

        // Fall back to the meta tag some pages carry, or the form field.
        Match meta = CsrfMeta().Match(html);
        if (meta.Success)
        {
            return meta.Groups[1].Value;
        }

        return ExtractFormToken(html);
    }

    [GeneratedRegex(@"name=""_token""[^>]*value=""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex FormToken();

    [GeneratedRegex(@"TOKEN\s*=\s*['""]([^'""]+)['""]")]
    private static partial Regex CsrfJsVar();

    [GeneratedRegex(@"<meta\s+name=""csrf-token""\s+content=""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex CsrfMeta();
}
