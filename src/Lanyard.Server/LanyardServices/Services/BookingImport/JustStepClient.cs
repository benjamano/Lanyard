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

    // Shown when Just Step turns down the email/password. The import records these runs as
    // Login failed, so it matches on this exact text rather than a loose substring.
    public const string RejectedSignInMessage = "Just Step Online rejected those sign-in details.";

    // Shown when Just Step accepts the password but holds the account on its "Verify your email
    // address" page until someone opens the confirmation link it emails.
    public const string EmailVerificationMessage =
        "Just Step Online wants this account's email address verified before it shows bookings. Sign in to Just Step Online, send the confirmation link, open it from that inbox, then press Run now.";

    public const string ReportChangedMessage =
        "Just Step Online's booking report looked different than expected, so nothing was imported.";

    public const string PageTooLongMessage =
        "Just Step Online sent a page that was too long to read in full, so nothing was imported.";

    public const int MaxResponseBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan OverallTimeout = TimeSpan.FromSeconds(45);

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

    public async Task<Result<IReadOnlyList<ExternalBookingDto>>> FetchBookingsAsync(
        string username, string password, DateOnly from, DateOnly to, bool withEmails, CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(OverallTimeout);

        try
        {
            HttpClient client = httpClientFactory.CreateClient(HttpClientName);
            Dictionary<string, string> cookies = [];

            Result<bool> login = await SignInAsync(client, cookies, username, password, timeout.Token);
            if (!login.IsSuccess)
            {
                return Result<IReadOnlyList<ExternalBookingDto>>.Fail(login.Error!);
            }

            // The report page carries the CSRF token the AJAX endpoint checks.
            (string reportPage, _, string? reportRedirect) = await SendAsync(client, HttpMethod.Get, ReportPagePath, cookies, null, null, timeout.Token);

            // Checked before the token: the verify page has its own forms, so it carries a token too.
            if (IsEmailVerificationGate(reportRedirect, reportPage))
            {
                return Result<IReadOnlyList<ExternalBookingDto>>.Fail(EmailVerificationMessage);
            }

            string? csrf = ExtractCsrfToken(reportPage);

            if (csrf is null)
            {
                return Result<IReadOnlyList<ExternalBookingDto>>.Fail("Signed in, but Just Step Online's report page looked different than expected.");
            }

            Dictionary<string, string> form = new()
            {
                ["fromdate"] = from.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture),
                ["todate"] = to.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture),
                ["report_type"] = "2",
                ["is_report"] = "2",
                ["report_by"] = "-1"
            };

            Dictionary<string, string> headers = new()
            {
                ["X-CSRF-TOKEN"] = csrf,
                ["X-Requested-With"] = "XMLHttpRequest"
            };

            (string reportHtml, HttpStatusCode status, string? reportDataRedirect) = await SendAsync(client, HttpMethod.Post, ReportDataPath, cookies, form, headers, timeout.Token);

            if (IsEmailVerificationGate(reportDataRedirect, reportHtml))
            {
                return Result<IReadOnlyList<ExternalBookingDto>>.Fail(EmailVerificationMessage);
            }

            if (status != HttpStatusCode.OK || string.IsNullOrWhiteSpace(reportHtml))
            {
                return Result<IReadOnlyList<ExternalBookingDto>>.Fail($"Just Step Online's booking report returned {(int)status}.");
            }

            IReadOnlyList<ExternalBookingDto>? bookings = JustStepReportParser.Parse(reportHtml);
            if (bookings is null)
            {
                return Result<IReadOnlyList<ExternalBookingDto>>.Fail(ReportChangedMessage);
            }

            if (withEmails && bookings.Count > 0)
            {
                form["report_type"] = "3";
                IReadOnlyDictionary<string, string> emails = await FetchEmailsAsync(client, cookies, form, headers, timeout.Token, cancellationToken);
                bookings = [.. bookings.Select(x => emails.TryGetValue(x.Ref, out string? email) ? x with { ContactEmail = email } : x)];
            }

            return Result<IReadOnlyList<ExternalBookingDto>>.Ok(bookings);
        }
        catch (ResponseTooLongException)
        {
            return Result<IReadOnlyList<ExternalBookingDto>>.Fail(PageTooLongMessage);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Result<IReadOnlyList<ExternalBookingDto>>.Fail("Just Step Online took too long to answer.");
        }
        catch (HttpRequestException ex)
        {
            logger.LogInformation("Just Step booking fetch failed: {Error}", ex.Message);
            return Result<IReadOnlyList<ExternalBookingDto>>.Fail("Couldn't reach Just Step Online. Check the connection and try again.");
        }
    }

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
