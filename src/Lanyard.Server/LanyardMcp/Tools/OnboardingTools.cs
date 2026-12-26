using System.ComponentModel;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Onboarding;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record OnboardingAttachment(Guid Id, string? FileName);

public record WelcomeEmailSettings(
    int? LocationId, bool SetUp, bool SendWelcomeEmail, string? Subject, string? BodyHtml, bool AttachDocuments, List<OnboardingAttachment> Attachments, List<int> LocationsWithTheirOwn);

public record WelcomeEmailPreview(bool WillSend, string? Subject, string? BodyHtml);

// The Onboarding page. The service checks nothing, so the company comes from the key and the
// location is checked here. A manager may change the company's own settings, as on the page.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
[RequiresFeature(CompanyFeature.Onboarding)]
public class OnboardingTools(IOnboardingService onboarding, ICompanyLocationService companyLocations, AgentCaller caller)
{
    private const string LocationHelp = "Leave out for the company's, which locations without their own use.";

    [McpServerTool(Name = "lanyard_onboarding_get", Title = "Welcome email settings", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The welcome email new staff get and the documents attached to it.")]
    public async Task<WelcomeEmailSettings> GetAsync([Description(LocationHelp)] int? locationId = null) => await DescribeAsync(await CheckLocationAsync(locationId));

    [McpServerTool(Name = "lanyard_onboarding_preview", Title = "Welcome email for a location", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The welcome email someone added at a location now would get, after the company's settings are filled in.")]
    public async Task<WelcomeEmailPreview> PreviewAsync([Description("Leave out for your current location.")] int? locationId = null, CancellationToken cancellationToken = default)
    {
        CompanyOnboardingSettings? applies = AgentCaller.Unwrap(await onboarding.GetEffectiveSettingsAsync(
            await caller.GetCompanyIdAsync(), await CheckLocationAsync(await caller.ResolveLocationAsync(locationId)), cancellationToken));

        return new WelcomeEmailPreview(applies?.SendWelcomeEmail == true, applies?.WelcomeEmailSubject, applies?.WelcomeEmailBodyHtml);
    }

    [McpServerTool(Name = "lanyard_onboarding_update", Title = "Change the welcome email", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes the welcome email. Only what you pass is changed. Saving for a location gives it settings of its own, starting from the company's. Attachments aren't copied.")]
    public async Task<WelcomeEmailSettings> UpdateAsync(
        bool? sendWelcomeEmail = null, string? subject = null, string? bodyHtml = null, bool? attachDocuments = null, [Description(LocationHelp)] int? locationId = null)
    {
        int companyId = await caller.GetCompanyIdAsync();
        int? location = await CheckLocationAsync(locationId);
        CompanyOnboardingSettings row = AgentCaller.Unwrap(await onboarding.GetSettingsAsync(companyId, location))
            ?? await NewSettingsAsync(companyId, location);
        row.SendWelcomeEmail = sendWelcomeEmail ?? row.SendWelcomeEmail;
        row.WelcomeEmailSubject = ToolFormat.Text(subject, row.WelcomeEmailSubject);
        row.WelcomeEmailBodyHtml = ToolFormat.Text(bodyHtml, row.WelcomeEmailBodyHtml);
        row.AutoAttachStandingDocuments = attachDocuments ?? row.AutoAttachStandingDocuments;
        AgentCaller.Unwrap(await onboarding.SaveSettingsAsync(row));

        return await DescribeAsync(location);
    }

    // A location's row replaces the company's completely, so it starts as a copy: a blank one would
    // stop that location's welcome email when only the subject was meant to change.
    private async Task<CompanyOnboardingSettings> NewSettingsAsync(int companyId, int? location)
    {
        CompanyOnboardingSettings? company = location is null ? null : AgentCaller.Unwrap(await onboarding.GetSettingsAsync(companyId, null));

        return new CompanyOnboardingSettings
        {
            CompanyId = companyId,
            LocationId = location,
            SendWelcomeEmail = company?.SendWelcomeEmail ?? false,
            WelcomeEmailSubject = company?.WelcomeEmailSubject,
            WelcomeEmailBodyHtml = company?.WelcomeEmailBodyHtml,
            AutoAttachStandingDocuments = company?.AutoAttachStandingDocuments ?? false
        };
    }

    // The page's file picker shows the whole file library, so it's only for people who may see that.
    [McpServerTool(Name = "lanyard_onboarding_attachments_add", Title = "Attach a file to the welcome email", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Attaches a file from Files to the welcome email.")]
    [Authorize(Roles = "Admin,CanManageFiles")]
    public async Task<WelcomeEmailSettings> AddAttachmentAsync(Guid fileId, [Description(LocationHelp)] int? locationId = null)
    {
        int? location = await CheckLocationAsync(locationId);
        AgentCaller.Unwrap(await onboarding.AddStandingAttachmentAsync(await caller.GetCompanyIdAsync(), location, fileId));

        return await DescribeAsync(location);
    }

    [McpServerTool(Name = "lanyard_onboarding_attachments_remove", Title = "Remove a welcome email attachment", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Stops attaching a file to the welcome email. The file stays in Files.")]
    public async Task<WelcomeEmailSettings> RemoveAttachmentAsync(Guid attachmentId, [Description(LocationHelp)] int? locationId = null)
    {
        int? location = await CheckLocationAsync(locationId);

        if ((await DescribeAsync(location)).Attachments.All(x => x.Id != attachmentId))
        {
            throw new McpException("There is no such attachment. Call lanyard_onboarding_get.");
        }

        AgentCaller.Unwrap(await onboarding.RemoveStandingAttachmentAsync(attachmentId));

        return await DescribeAsync(location);
    }

    // As the page's list: any of the company's for an Admin, and the ones a manager works at.
    private async Task<int?> CheckLocationAsync(int? locationId)
    {
        if (locationId is not int id)
        {
            return null;
        }

        int companyId = await caller.GetCompanyIdAsync();
        List<Location> allowed = AgentCaller.Unwrap((await caller.GetScopeAsync()).IsAdmin
            ? await companyLocations.GetLocationsAsync(companyId)
            : await companyLocations.GetLocationsForUserAsync(await caller.GetUserIdAsync()));

        return allowed.Any(x => x.Id == id && x.CompanyId == companyId) ? id : throw new McpException("You can't use that location.");
    }

    private async Task<WelcomeEmailSettings> DescribeAsync(int? locationId)
    {
        int companyId = await caller.GetCompanyIdAsync();
        CompanyOnboardingSettings? x = AgentCaller.Unwrap(await onboarding.GetSettingsAsync(companyId, locationId));

        return new WelcomeEmailSettings(locationId, x is not null, x?.SendWelcomeEmail == true, x?.WelcomeEmailSubject, x?.WelcomeEmailBodyHtml, x?.AutoAttachStandingDocuments == true,
            [.. AgentCaller.Unwrap(await onboarding.GetStandingAttachmentsAsync(companyId, locationId)).Select(a => new OnboardingAttachment(a.Id, a.FileMetadata?.FileName))],
            AgentCaller.Unwrap(await onboarding.GetLocationIdsWithSettingsAsync(companyId)));
    }
}
