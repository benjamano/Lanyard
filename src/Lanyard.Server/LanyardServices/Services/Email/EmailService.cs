using Lanyard.Application.Services.Demo;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Feedback;
using Lanyard.Infrastructure.DTO.Notifications;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Lanyard.Application.Services.Email;

public class EmailService : IEmailService
{
    private readonly HttpClient _httpClient;
    private readonly IOptions<EmailOptions> _options;
    private readonly ILogger<EmailService> _logger;
    private readonly IDemoDirectory? _demoDirectory;

    public EmailService(HttpClient httpClient, IOptions<EmailOptions> options, ILogger<EmailService> logger, IDemoDirectory? demoDirectory = null)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
        _demoDirectory = demoDirectory;
    }

    public async Task<Result<bool>> SendSetPasswordEmailAsync(UserProfile user, string setPasswordUrl, string? logoUrl, string accentColorHex, string? locationName)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Result<bool>.Fail("User has no email address to send a link to.");
        }

        string html = Page("Set your password", BuildSetPasswordHtml(user.GetGreetingName(), user.UserName ?? user.Email, setPasswordUrl, accentColorHex, locationName), logoUrl, accentColorHex, setPasswordUrl);

        return await SendResendEmailAsync(user.Id, user.Email, "Set your Lanyard password", html);
    }

    public async Task<Result<bool>> SendCourseRecurrenceReminderEmailAsync(UserProfile user, string courseName, string trainingUrl, string? logoUrl, string accentColorHex)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Result<bool>.Fail("User has no email address to send a link to.");
        }

        string html = Page("Time to retake a course", BuildRecurrenceReminderHtml(user.GetGreetingName(), courseName, trainingUrl, accentColorHex), logoUrl, accentColorHex);

        return await SendResendEmailAsync(user.Id, user.Email, $"Time to retake: {courseName}", html);
    }

    public async Task<Result<bool>> SendTwoFactorCodeEmailAsync(UserProfile user, string code)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Result<bool>.Fail("User has no email address to send a code to.");
        }

        string html = Page("Your sign-in code", BuildTwoFactorCodeHtml(user.GetGreetingName(), code), null, null);

        return await SendResendEmailAsync(user.Id, user.Email, "Your Lanyard sign-in code", html);
    }

    public async Task<Result<bool>> SendTrainingAssignedEmailAsync(UserProfile user, string courseName, DateTime? dueDate, string trainingUrl, string? logoUrl, string accentColorHex)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Result<bool>.Fail("User has no email address to send a link to.");
        }

        string html = Page("New training for you", BuildTrainingAssignedHtml(user.GetGreetingName(), courseName, dueDate, trainingUrl, accentColorHex), logoUrl, accentColorHex);

        return await SendResendEmailAsync(user.Id, user.Email, $"New training assigned: {courseName}", html);
    }

    public async Task<Result<bool>> SendTrainingDueSoonEmailAsync(UserProfile user, string courseName, DateTime dueDate, string trainingUrl, string? logoUrl, string accentColorHex)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Result<bool>.Fail("User has no email address to send a link to.");
        }

        string html = Page("Training due soon", BuildTrainingDueSoonHtml(user.GetGreetingName(), courseName, dueDate, trainingUrl, accentColorHex), logoUrl, accentColorHex);

        return await SendResendEmailAsync(user.Id, user.Email, $"Training due soon: {courseName}", html);
    }

    public async Task<Result<bool>> SendCourseCompletionCertificateEmailAsync(UserProfile user, string courseName, byte[] certificatePdf, string? logoUrl, string accentColorHex)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Result<bool>.Fail("User has no email address to send a certificate to.");
        }

        string html = Page("Course passed", BuildCourseCompletionCertificateHtml(user.GetGreetingName(), courseName, PublicUrl("/training"), accentColorHex), logoUrl, accentColorHex);

        EmailAttachment attachment = new(BuildCertificateFileName(courseName), certificatePdf);

        return await SendResendEmailAsync(user.Id, user.Email, $"Certificate: {courseName}", html, [attachment]);
    }

    public async Task<Result<bool>> SendStaffDocumentExpiryReminderEmailAsync(UserProfile user, string documentTypeName, DateTime expiryDate, int daysBeforeExpiry, string? logoUrl, string accentColorHex)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Result<bool>.Fail("User has no email address to send a link to.");
        }

        string html = Page("Document expiring soon", BuildStaffDocumentExpiryReminderHtml(user.GetGreetingName(), documentTypeName, expiryDate, daysBeforeExpiry), logoUrl, accentColorHex);

        return await SendResendEmailAsync(user.Id, user.Email, $"Expiring soon: {documentTypeName}", html);
    }

    public async Task<Result<bool>> SendOnboardingWelcomeEmailAsync(UserProfile user, string subject, string bodyHtml, string? logoUrl, string accentColorHex, IReadOnlyList<EmailAttachment> attachments)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Result<bool>.Fail("User has no email address to send a welcome email to.");
        }

        string html = Page(subject, BuildOnboardingWelcomeHtml(user.GetGreetingName(), bodyHtml), logoUrl, accentColorHex);

        return await SendResendEmailAsync(user.Id, user.Email, subject, html, attachments);
    }

    // Resend takes the filename verbatim into the Content-Disposition header, so anything
    // that would need quoting or escaping there is stripped rather than passed through.
    private static string BuildCertificateFileName(string courseName)
    {
        string safeCourseName = new string(courseName.Where(c => char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_').ToArray()).Trim();

        return string.IsNullOrWhiteSpace(safeCourseName) ? "Certificate.pdf" : $"{safeCourseName} Certificate.pdf";
    }

    public async Task<Result<bool>> SendRotaChangedEmailAsync(UserProfile user, string locationName, IReadOnlyList<ShiftEmailLine> added, IReadOnlyList<ShiftEmailLine> changed, IReadOnlyList<ShiftEmailLine> removed, string myShiftsUrl, string? logoUrl, string accentColorHex)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Result<bool>.Fail("User has no email address to send their rota to.");
        }

        // "Your shifts" when it's all new (the usual monthly publish); "has changed" as soon as
        // anything they'd already been told about moved or went, so a last-minute change stands out.
        bool onlyNew = changed.Count == 0 && removed.Count == 0;
        string subject = onlyNew
            ? $"Your shifts at {locationName}"
            : $"Your rota at {locationName} has changed";

        string html = Page(onlyNew ? "Your shifts are published" : "Your rota has changed", BuildRotaChangedHtml(user.GetGreetingName(), locationName, added, changed, removed, onlyNew, myShiftsUrl, accentColorHex), logoUrl, accentColorHex, myShiftsUrl);

        return await SendResendEmailAsync(user.Id, user.Email, subject, html);
    }

    public async Task<Result<bool>> SendShiftReminderEmailAsync(UserProfile user, string locationName, ShiftEmailLine shift, string dayLabel, string myShiftsUrl, string? logoUrl, string accentColorHex)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Result<bool>.Fail("User has no email address to send a reminder to.");
        }

        string html = Page("Shift reminder", BuildShiftReminderHtml(user.GetGreetingName(), locationName, shift, dayLabel, myShiftsUrl, accentColorHex), logoUrl, accentColorHex, myShiftsUrl);

        return await SendResendEmailAsync(user.Id, user.Email, $"Reminder: you're working {dayLabel}, {shift.TimeRange}", html);
    }

    public async Task<Result<bool>> SendTimeOffRequestedEmailAsync(UserProfile manager, string requesterName, string typeName, DateOnly start, DateOnly end, string amount, string? notes, string approvalsUrl, string? logoUrl, string accentColorHex)
    {
        if (string.IsNullOrWhiteSpace(manager.Email))
        {
            return Result<bool>.Fail("User has no email address to send the request to.");
        }

        string html = Page("Time off request", BuildTimeOffRequestedHtml(manager.GetGreetingName(), requesterName, typeName, start, end, amount, notes, approvalsUrl, accentColorHex), logoUrl, accentColorHex, approvalsUrl);

        return await SendResendEmailAsync(manager.Id, manager.Email, $"{requesterName} has asked for time off", html);
    }

    public async Task<Result<bool>> SendTimeOffDecisionEmailAsync(UserProfile user, string typeName, DateOnly start, DateOnly end, TimeOffEmailOutcome outcome, string? reason, string? decidedByName, string myTimeOffUrl, string? logoUrl, string accentColorHex)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Result<bool>.Fail("User has no email address to send the decision to.");
        }

        string subject = outcome switch
        {
            TimeOffEmailOutcome.Approved => "Your time off is approved",
            TimeOffEmailOutcome.Rejected => "Your time off wasn't approved",
            TimeOffEmailOutcome.Withdrawn => "Your approved time off has been withdrawn",
            TimeOffEmailOutcome.CutShort => "Your time off has been cut short",
            _ => "Time off has been recorded for you"
        };

        string html = Page(subject, BuildTimeOffDecisionHtml(user.GetGreetingName(), typeName, start, end, outcome, reason, decidedByName, myTimeOffUrl, accentColorHex), logoUrl, accentColorHex, myTimeOffUrl);

        return await SendResendEmailAsync(user.Id, user.Email, subject, html);
    }

    public async Task<Result<bool>> SendNoticeEmailAsync(UserProfile user, string subject, IReadOnlyList<string> lines, string buttonLabel, string url, string? logoUrl, string accentColorHex)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Result<bool>.Fail("User has no email address to send the notification to.");
        }

        string html = Page(subject, BuildNoticeHtml(user.GetGreetingName(), lines, buttonLabel, url, accentColorHex), logoUrl, accentColorHex, url);

        return await SendResendEmailAsync(user.Id, user.Email, subject, html);
    }

    public async Task<Result<bool>> SendContactEnquiryEmailAsync(string toEmail, ContactEnquiry enquiry)
    {
        string subject = enquiry.Venue is null
            ? $"Lanyard enquiry from {enquiry.Name}"
            : $"Lanyard enquiry from {enquiry.Name} ({enquiry.Venue})";

        return await SendResendEmailAsync(null, toEmail, subject, Page("New enquiry from the Lanyard homepage", BuildContactEnquiryHtml(enquiry), null, null), replyTo: enquiry.Email);
    }

    public async Task<Result<bool>> SendFeedbackReceivedEmailAsync(UserProfile admin, FeedbackEmail feedback)
    {
        if (string.IsNullOrWhiteSpace(admin.Email))
        {
            return Result<bool>.Fail("Admin has no email address.");
        }

        string from = feedback.CompanyName is null ? feedback.SenderName : $"{feedback.SenderName} ({feedback.CompanyName})";
        string subject = $"Lanyard feedback: {FeedbackScoreText(feedback.Kind, feedback.Score)} from {from}";

        return await SendResendEmailAsync(admin.Id, admin.Email, subject, Page("New Lanyard feedback", BuildFeedbackReceivedHtml(feedback), null, null, feedback.InboxUrl), replyTo: feedback.SenderEmail);
    }

    // "Thumbs up", "Thumbs down" or "4/5 stars" - for subject lines, where an emoji may not render.
    public static string FeedbackScoreText(FeedbackKind kind, int score) => kind == FeedbackKind.Thumbs
        ? score > 0 ? "Thumbs up" : "Thumbs down"
        : $"{score}/5 stars";

    // Single decision point for the Resend HTTP call - the config check, request shape,
    // auth header, and error handling used to be copy-pasted into each Send*Async method above.
    // userId is null for mail that isn't to an account (the contact form's enquiries).
    private async Task<Result<bool>> SendResendEmailAsync(
        string? userId, string toEmail, string subject, string html,
        IReadOnlyList<EmailAttachment>? attachments = null, string? replyTo = null)
    {
        try
        {
            // The public demo is full of made-up people, and visitors can type anyone's address
            // into it - so nothing addressed to a demo account ever leaves. Reported as sent so
            // the demo's flows (inviting a user, approving time off) behave as they would for real.
            if (userId is not null && _demoDirectory is not null && await _demoDirectory.IsDemoUserAsync(userId))
            {
                _logger.LogInformation("Not emailing {UserId}: demo account", userId);
                return Result<bool>.Ok(true);
            }

            EmailOptions config = _options.Value;

            if (string.IsNullOrWhiteSpace(config.ResendApiKey) || string.IsNullOrWhiteSpace(config.FromAddress))
            {
                return Result<bool>.Fail("Email is not configured (missing Resend API key or From address).");
            }

            string from = $"{config.FromName} <{config.FromAddress}>";

            // Optional keys are left out rather than sent as null: Resend rejects a null
            // "attachments" key. Without them the body is the same from/to/subject/html it has
            // always been.
            Dictionary<string, object> payload = new()
            {
                ["from"] = from,
                ["to"] = new[] { toEmail },
                ["subject"] = subject,
                ["html"] = html,
            };

            if (replyTo is not null)
            {
                payload["reply_to"] = replyTo;
            }

            if (attachments is { Count: > 0 })
            {
                payload["attachments"] = attachments
                    .Select(x => new { filename = x.FileName, content = Convert.ToBase64String(x.Content) })
                    .ToArray();
            }

            HttpRequestMessage request = new(HttpMethod.Post, "emails")
            {
                Content = JsonContent.Create(payload)
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ResendApiKey);

            HttpResponseMessage response = await _httpClient.SendAsync(request);

            if (!response.IsSuccessStatusCode)
            {
                string body = await response.Content.ReadAsStringAsync();
                _logger.LogError("Resend email send failed ({StatusCode}): {Body}", response.StatusCode, body);
                return Result<bool>.Fail($"Email provider returned {(int)response.StatusCode}.");
            }

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Exception sending email to {UserId}", userId);
            return Result<bool>.Fail(ex.Message);
        }
    }

    // Every email goes out in EmailLayout's badge look, with the company's logo on the band. Lanyard's
    // own logo (wwwroot/logo.png) stands in when the company has none, and the λ icon (icon-192.png)
    // signs off the footer. Both need an absolute, externally reachable URL, so they come from
    // PublicBaseUrl, or failing that the origin of a link the email already carries (the invite email
    // builds its link off the live request when PublicBaseUrl is unset). With neither, they're left out.
    // An address on this site, or null when the site's own address isn't set.
    private string? PublicUrl(string path) => _options.Value.PublicBaseUrl is { Length: > 0 } baseUrl
        ? $"{baseUrl.TrimEnd('/')}/{path.TrimStart('/')}"
        : null;

    private string Page(string title, string contentHtml, string? companyLogoUrl, string? accentColorHex, string? linkUrl = null)
    {
        string? origin = PublicOrigin(linkUrl);

        return EmailLayout.Page(
            title,
            contentHtml,
            companyLogoUrl ?? (origin is null ? null : $"{origin}/logo.png"),
            accentColorHex,
            origin is null ? null : $"{origin}/icon-192.png",
            companyLogoUrl is null ? "Lanyard" : "Company logo");
    }

    private string? PublicOrigin(string? linkUrl)
    {
        string? baseUrl = _options.Value.PublicBaseUrl;

        // Only a web link counts: with no PublicBaseUrl, links are relative ("/rota"), and on Linux
        // Uri reads those as file paths, which would give a "file:" origin and broken images.
        if (string.IsNullOrWhiteSpace(baseUrl)
            && Uri.TryCreate(linkUrl, UriKind.Absolute, out Uri? linkUri)
            && (linkUri.Scheme == Uri.UriSchemeHttp || linkUri.Scheme == Uri.UriSchemeHttps))
        {
            baseUrl = linkUri.GetLeftPart(UriPartial.Authority);
        }

        return string.IsNullOrWhiteSpace(baseUrl) ? null : baseUrl.TrimEnd('/');
    }

    private static string Hi(string greetingName) =>
        $"""<p style="{EmailLayout.Paragraph}">Hi {WebUtility.HtmlEncode(greetingName)},</p>""";

    private static string P(string html) => $"""<p style="{EmailLayout.Paragraph}">{html}</p>""";

    private static string Strong(string text) => $"<strong>{WebUtility.HtmlEncode(text)}</strong>";

    private static string Quote(string text) => EmailLayout.Note($"“{WebUtility.HtmlEncode(text)}”");

    // Typed text with its line breaks kept, and everything in it encoded.
    private static string MultiLine(string text) =>
        string.Join("<br>", text.Split('\n').Select(line => WebUtility.HtmlEncode(line.TrimEnd('\r'))));

    private static string BuildTwoFactorCodeHtml(string greetingName, string code) => $"""
        {Hi(greetingName)}
        {P("Enter this code to finish signing in:")}
        {EmailLayout.Code(code)}
        {EmailLayout.Small("It expires in a few minutes. If you didn't try to sign in, you can ignore this email.")}
        """;

    private static string BuildRecurrenceReminderHtml(string greetingName, string courseName, string trainingUrl, string accentColorHex) => $"""
        {Hi(greetingName)}
        {P($"It's time to retake {Strong(courseName)}. Your last completion has expired and needs renewing.")}
        {EmailLayout.Button(trainingUrl, "Open training", accentColorHex)}
        """;

    private static string BuildTrainingAssignedHtml(string greetingName, string courseName, DateTime? dueDate, string trainingUrl, string accentColorHex)
    {
        string due = dueDate is not null
            ? P($"It's due by <strong>{dueDate.Value.Date:d MMMM yyyy}</strong>.")
            : string.Empty;

        return $"""
            {Hi(greetingName)}
            {P($"You've been given a new training course: {Strong(courseName)}.")}
            {due}
            {EmailLayout.Button(trainingUrl, "Open training", accentColorHex)}
            """;
    }

    private static string BuildTrainingDueSoonHtml(string greetingName, string courseName, DateTime dueDate, string trainingUrl, string accentColorHex) => $"""
        {Hi(greetingName)}
        {P($"Your training course {Strong(courseName)} is due soon, by <strong>{dueDate.Date:d MMMM yyyy}</strong>.")}
        {EmailLayout.Button(trainingUrl, "Open training", accentColorHex)}
        """;

    private static string BuildCourseCompletionCertificateHtml(string greetingName, string courseName, string? trainingUrl, string accentColorHex) => $"""
        {Hi(greetingName)}
        {P($"You passed {Strong(courseName)}.")}
        {P("Your certificate is attached to this email as a PDF. You can download it again at any time from My training.")}
        {(trainingUrl is null ? string.Empty : EmailLayout.Button(trainingUrl, "Open training", accentColorHex))}
        """;

    private static string BuildStaffDocumentExpiryReminderHtml(string greetingName, string documentTypeName, DateTime expiryDate, int daysBeforeExpiry) => $"""
        {Hi(greetingName)}
        {P($"Your {Strong(documentTypeName)} expires in <strong>{daysBeforeExpiry} day{(daysBeforeExpiry == 1 ? "" : "s")}</strong>, on <strong>{expiryDate.Date:d MMMM yyyy}</strong>. Please renew it and give the new one to your manager.")}
        {EmailLayout.Note("If your manager already has the new one, you can ignore this reminder.")}
        """;

    // The admin-authored body is arbitrary Quill HTML - fundamentally untrusted the moment it's
    // read back out of storage. Sanitized here, right before it leaves the app in an email, not
    // at save time - matches RenderTextAreaWidget.razor's "sanitize at the point it becomes live
    // markup" precedent, and this is a stronger case for it since the output goes to third-party
    // mail clients rather than just back into our own page.
    private static readonly Ganss.Xss.HtmlSanitizer _welcomeEmailSanitizer = new();

    private static string BuildOnboardingWelcomeHtml(string greetingName, string bodyHtml) => $"""
        {Hi(greetingName)}
        <div>{_welcomeEmailSanitizer.Sanitize(bodyHtml)}</div>
        """;

    private static string BuildSetPasswordHtml(string greetingName, string username, string setPasswordUrl, string accentColorHex, string? locationName)
    {
        string location = locationName is not null
            ? P($"Sign in at: {Strong(locationName)}")
            : string.Empty;

        return $"""
            {Hi(greetingName)}
            {P("You've been given a Lanyard account. Your username is:")}
            {EmailLayout.Code(username, monospace: false)}
            {location}
            {EmailLayout.Button(setPasswordUrl, "Set your password", accentColorHex)}
            {EmailLayout.Small("This link expires in 7 days. If it has run out, ask an administrator to send you a new one.")}
            """;
    }

    // --- Staff scheduling emails -------------------------------------------------------------

    private static string ShiftLinesHtml(string heading, IReadOnlyList<ShiftEmailLine> lines, bool struckThrough = false)
    {
        if (lines.Count == 0)
        {
            return string.Empty;
        }

        string style = struckThrough ? "text-decoration: line-through; color: #5c5c66;" : string.Empty;
        string items = string.Concat(lines
            .OrderBy(x => x.Date)
            .Select(x => $"""<li style="margin: 0 0 4px; {style}">{WebUtility.HtmlEncode(ShiftLineText(x))}</li>"""));

        return $"""<p style="margin: 0 0 6px;"><strong>{WebUtility.HtmlEncode(heading)}</strong></p><ul style="margin: 0 0 14px; padding-left: 20px;">{items}</ul>""";
    }

    // "Mon 5 Oct · 09:00–17:00 · Supervisor"
    private static string ShiftLineText(ShiftEmailLine line)
    {
        string text = $"{line.Date.ToString("ddd d MMM", RotaFormat.Uk)} · {line.TimeRange}";

        return line.PositionName is string position ? $"{text} · {position}" : text;
    }

    private static string BuildRotaChangedHtml(string greetingName, string locationName, IReadOnlyList<ShiftEmailLine> added, IReadOnlyList<ShiftEmailLine> changed, IReadOnlyList<ShiftEmailLine> removed, bool onlyNew, string myShiftsUrl, string accentColorHex)
    {
        string intro = onlyNew
            ? $"Your shifts at {Strong(locationName)} have been published."
            : $"Your rota at {Strong(locationName)} has changed.";

        return $"""
            {Hi(greetingName)}
            {P(intro)}
            {ShiftLinesHtml(onlyNew ? "Your shifts" : "New shifts", added)}
            {ShiftLinesHtml("Changed (new times shown)", changed)}
            {ShiftLinesHtml("Removed", removed, struckThrough: true)}
            {EmailLayout.Button(myShiftsUrl, "Open rota", accentColorHex)}
            {EmailLayout.Note("If you can't work a shift, speak to your manager as soon as you can.")}
            """;
    }

    private static string BuildShiftReminderHtml(string greetingName, string locationName, ShiftEmailLine shift, string dayLabel, string myShiftsUrl, string accentColorHex)
    {
        string position = shift.PositionName is string name ? $" as {Strong(name)}" : string.Empty;

        return $"""
            {Hi(greetingName)}
            {P($"You're working {WebUtility.HtmlEncode(dayLabel)} at {Strong(locationName)}{position}: {Strong(ShiftLineText(shift with { PositionName = null }))}.")}
            {EmailLayout.Button(myShiftsUrl, "Open rota", accentColorHex)}
            """;
    }

    // Everything in it was typed by a stranger, so all of it is encoded.
    private static string BuildContactEnquiryHtml(ContactEnquiry enquiry)
    {
        string venue = enquiry.Venue is null
            ? string.Empty
            : P($"<strong>Venue:</strong> {WebUtility.HtmlEncode(enquiry.Venue)}");

        return $"""
            {P($"<strong>From:</strong> {WebUtility.HtmlEncode(enquiry.Name)} &lt;{WebUtility.HtmlEncode(enquiry.Email)}&gt;")}
            {venue}
            {EmailLayout.Note(MultiLine(enquiry.Message))}
            {EmailLayout.Small("Reply to this email to answer them.")}
            """;
    }

    // The comment was typed by the sender, so it and every name are encoded.
    private static string BuildFeedbackReceivedHtml(FeedbackEmail feedback)
    {
        string score = feedback.Kind == FeedbackKind.Thumbs
            ? feedback.Score > 0 ? "Thumbs up" : "Thumbs down"
            : $"Rating: {feedback.Score} of 5";

        string comment = string.IsNullOrWhiteSpace(feedback.Comment)
            ? EmailLayout.Note("<em>No comment left.</em>")
            : EmailLayout.Note(MultiLine(feedback.Comment));

        string sender = feedback.SenderEmail is null
            ? WebUtility.HtmlEncode(feedback.SenderName)
            : $"{WebUtility.HtmlEncode(feedback.SenderName)} &lt;{WebUtility.HtmlEncode(feedback.SenderEmail)}&gt;";

        string where = string.Join(" · ", new[] { feedback.CompanyName, feedback.LocationName }
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => WebUtility.HtmlEncode(x!)));

        string whereHtml = where.Length == 0 ? string.Empty : P($"<strong>Where:</strong> {where}");

        return $"""
            <p style="margin: 0 0 12px; font-size: 20px;">{score}</p>
            {comment}
            {P($"<strong>From:</strong> {sender}")}
            {whereHtml}
            {P($"""<strong>Page:</strong> <a href="{WebUtility.HtmlEncode(feedback.PageUrl)}" style="color: {Lanyard.Infrastructure.Branding.BrandConstants.PrimaryColorHex};">{WebUtility.HtmlEncode(feedback.PageUrl)}</a>""")}
            {EmailLayout.Button(feedback.InboxUrl, "Open the feedback inbox", null)}
            {EmailLayout.Small("Reply to this email to answer them.")}
            """;
    }

    private static string BuildNoticeHtml(string greetingName, IReadOnlyList<string> lines, string buttonLabel, string url, string accentColorHex) => $"""
        {Hi(greetingName)}
        {string.Concat(lines.Select(line => P(WebUtility.HtmlEncode(line))))}
        {EmailLayout.Button(url, buttonLabel, accentColorHex)}
        """;

    private static string BuildTimeOffRequestedHtml(string greetingName, string requesterName, string typeName, DateOnly start, DateOnly end, string amount, string? notes, string approvalsUrl, string accentColorHex)
    {
        string notesHtml = string.IsNullOrWhiteSpace(notes) ? string.Empty : Quote(notes);

        return $"""
            {Hi(greetingName)}
            {P($"{Strong(requesterName)} has asked for {Strong(typeName.ToLower())}: {Strong(TimeOffFormat.DateRange(start, end))} ({WebUtility.HtmlEncode(amount)}).")}
            {notesHtml}
            {EmailLayout.Button(approvalsUrl, "Review request", accentColorHex)}
            """;
    }

    private static string BuildTimeOffDecisionHtml(string greetingName, string typeName, DateOnly start, DateOnly end, TimeOffEmailOutcome outcome, string? reason, string? decidedByName, string myTimeOffUrl, string accentColorHex)
    {
        string what = $"{Strong(typeName.ToLower())} for {Strong(TimeOffFormat.DateRange(start, end))}";
        string by = string.IsNullOrWhiteSpace(decidedByName) ? string.Empty : $" by {WebUtility.HtmlEncode(decidedByName)}";

        string message = outcome switch
        {
            TimeOffEmailOutcome.Approved => $"Your {what} has been approved{by}.",
            TimeOffEmailOutcome.Rejected => $"Your {what} wasn't approved{by}.",
            TimeOffEmailOutcome.Withdrawn => $"The approval for your {what} has been withdrawn{by}.",
            TimeOffEmailOutcome.CutShort => $"Your time off has been cut short{by}: {what} has been cancelled. The days before that still count as taken.",
            _ => $"Time off has been recorded for you{by}: {what}."
        };

        string reasonHtml = string.IsNullOrWhiteSpace(reason) ? string.Empty : Quote(reason);

        return $"""
            {Hi(greetingName)}
            {P(message)}
            {reasonHtml}
            {EmailLayout.Button(myTimeOffUrl, "See my time off", accentColorHex)}
            """;
    }
}
