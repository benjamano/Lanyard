using System.ComponentModel;
using Lanyard.Application.Services;
using Lanyard.Application.Services.StaffDocuments;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record DocumentTypeInfo(Guid Id, string Name, string? Description, bool NeedsExpiryDate, int SortOrder);

public record StaffDocumentInfo(Guid Id, Guid TypeId, string? Type, string? FileName, string? ExpiresOn, string? RemindOn, string UploadedOn);

public record StaffDocumentFile(string FileName, string? ContentType, long Bytes, string ContentBase64);

// The document types page, and the documents tab of the user editor. These hold passports and
// certificates, so every one is checked against the person it belongs to.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
[RequiresFeature(CompanyFeature.Onboarding)]
public class StaffDocumentTools(IStaffDocumentService documents, IStaffDocumentTypeService types, AgentCaller caller)
{
    // What an agent can reasonably hold in one message.
    private const int MaxBytes = 5 * 1024 * 1024;

    [McpServerTool(Name = "lanyard_staff_document_types_list", Title = "Staff document types", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The kinds of document kept for staff, such as a first aid certificate.")]
    public async Task<List<DocumentTypeInfo>> TypesAsync() => [.. (await LoadTypesAsync()).Select(Describe)];

    [McpServerTool(Name = "lanyard_staff_document_types_add", Title = "Add a staff document type", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds a kind of document that can be kept for staff.")]
    public async Task<DocumentTypeInfo> AddTypeAsync(
        string name, [Description("Whether each document needs expiry and reminder dates.")] bool needsExpiryDate, string? description = null) =>
        Describe(AgentCaller.Unwrap(await types.SaveDocumentTypeAsync(new StaffDocumentType
        {
            CompanyId = await caller.GetCompanyIdAsync(),
            Name = name.Trim(),
            Description = ToolFormat.Text(description, null),
            RequiresExpiryDate = needsExpiryDate,
            SortOrder = (await LoadTypesAsync()).Count
        })));

    [McpServerTool(Name = "lanyard_staff_document_types_update", Title = "Change a staff document type", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes a document type. Only what you pass is changed.")]
    public async Task<DocumentTypeInfo> UpdateTypeAsync(
        Guid typeId, string? name = null, bool? needsExpiryDate = null, [Description("An empty string removes it.")] string? description = null, int? sortOrder = null)
    {
        StaffDocumentType type = await FindTypeAsync(typeId);
        type.Name = name?.Trim() ?? type.Name;
        type.Description = ToolFormat.Text(description, type.Description);
        type.RequiresExpiryDate = needsExpiryDate ?? type.RequiresExpiryDate;
        type.SortOrder = sortOrder ?? type.SortOrder;

        return Describe(AgentCaller.Unwrap(await types.SaveDocumentTypeAsync(type)));
    }

    [McpServerTool(Name = "lanyard_staff_document_types_remove", Title = "Remove a staff document type", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Stops a type being used for new documents. Documents already uploaded are kept.")]
    public async Task<bool> RemoveTypeAsync(Guid typeId)
    {
        await FindTypeAsync(typeId);

        return AgentCaller.Unwrap(await types.DeactivateDocumentTypeAsync(typeId));
    }

    [McpServerTool(Name = "lanyard_staff_documents_list", Title = "Someone's documents", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The documents held for a member of staff, and when they expire.")]
    public async Task<List<StaffDocumentInfo>> ListAsync([Description("From lanyard_people_list.")] string userId) =>
        [.. (await LoadAsync(userId)).Select(Describe)];

    [McpServerTool(Name = "lanyard_staff_documents_open", Title = "Open someone's document", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The file itself, base64 encoded, up to 5 MB. It can be a passport or a certificate, so only open one your user asked about.")]
    public async Task<StaffDocumentFile> OpenAsync([Description("From lanyard_people_list.")] string userId, Guid documentId, CancellationToken cancellationToken)
    {
        await FindAsync(userId, documentId);
        await using FileContent file = AgentCaller.Unwrap(await documents.OpenStaffDocumentFileAsync(
            documentId, await caller.GetUserIdAsync(), await caller.GetScopeAsync(), null, cancellationToken));

        if (file.TotalLength > MaxBytes)
        {
            throw new McpException("That file is over 5 MB, so open it in Lanyard.");
        }

        using MemoryStream content = new();
        await file.Stream.CopyToAsync(content, cancellationToken);

        return new StaffDocumentFile(file.Metadata.FileName, file.Metadata.ContentType, content.Length, Convert.ToBase64String(content.ToArray()));
    }

    [McpServerTool(Name = "lanyard_staff_documents_add", Title = "Upload someone's document", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Uploads a document for a member of staff, up to 5 MB.")]
    public async Task<StaffDocumentInfo> AddAsync(
        [Description("From lanyard_people_list.")] string userId,
        [Description("From lanyard_staff_document_types_list.")] Guid typeId,
        [Description("With its ending, such as first-aid.pdf.")] string fileName,
        [Description("The file, base64 encoded.")] string contentBase64,
        [Description("yyyy-MM-dd. Needed when the type says so.")] string? expiresOn = null,
        [Description("The day managers are reminded, yyyy-MM-dd. Needed when the type says so.")] string? remindOn = null,
        CancellationToken cancellationToken = default)
    {
        await caller.RequirePersonAsync(userId);
        await FindTypeAsync(typeId);

        // A path isn't a name, and base64 is a third bigger than the file it holds.
        string name = Path.GetFileName(fileName);
        byte[] bytes = contentBase64.Length <= MaxBytes / 3 * 4 + 4 && TryDecode(contentBase64, out byte[] decoded) && decoded.Length is > 0 and <= MaxBytes
            ? decoded
            : throw new McpException("contentBase64 must be a base64 encoded file of up to 5 MB.");

        using MemoryStream stream = new(bytes);
        FormFile file = new(stream, 0, bytes.Length, "file", name) { Headers = new HeaderDictionary(), ContentType = ContentType(name) };
        StaffDocument saved = AgentCaller.Unwrap(await documents.UploadStaffDocumentAsync(
            await caller.GetScopeAsync(), userId, typeId, file, Day(expiresOn, nameof(expiresOn)), Day(remindOn, nameof(remindOn)), await caller.GetUserIdAsync(), cancellationToken));

        return Describe(await FindAsync(userId, saved.Id));
    }

    [McpServerTool(Name = "lanyard_staff_documents_remove", Title = "Delete someone's document", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Deletes a document held for a member of staff.")]
    public async Task<bool> RemoveAsync([Description("From lanyard_people_list.")] string userId, Guid documentId, CancellationToken cancellationToken)
    {
        await FindAsync(userId, documentId);

        return AgentCaller.Unwrap(await documents.DeleteStaffDocumentAsync(await caller.GetScopeAsync(), documentId, cancellationToken));
    }

    private async Task<List<StaffDocument>> LoadAsync(string userId)
    {
        await caller.RequirePersonAsync(userId);

        return AgentCaller.Unwrap(await documents.GetStaffDocumentsForUserAsync(await caller.GetScopeAsync(), userId));
    }

    private async Task<StaffDocument> FindAsync(string userId, Guid documentId) =>
        (await LoadAsync(userId)).FirstOrDefault(x => x.Id == documentId)
            ?? throw new McpException("That person has no such document. Call lanyard_staff_documents_list.");

    private async Task<List<StaffDocumentType>> LoadTypesAsync() => AgentCaller.Unwrap(await types.GetDocumentTypesAsync(await caller.GetCompanyIdAsync()));

    private async Task<StaffDocumentType> FindTypeAsync(Guid typeId) =>
        (await LoadTypesAsync()).FirstOrDefault(x => x.Id == typeId)
            ?? throw new McpException("There is no such document type. Call lanyard_staff_document_types_list.");

    private static bool TryDecode(string value, out byte[] bytes)
    {
        byte[] buffer = new byte[value.Length / 4 * 3 + 3];
        bool valid = Convert.TryFromBase64String(value, buffer, out int length);
        bytes = valid ? buffer[..length] : [];

        return valid;
    }

    private static string ContentType(string fileName) =>
        new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider().TryGetContentType(fileName, out string? type) ? type : "application/octet-stream";

    // These two are stored as plain dates at midnight, not as a moment in venue time.
    private static DateTime? Day(string? value, string name) =>
        ToolFormat.OptionalDay(value, null, name) is DateOnly day ? day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) : null;

    private static string? Day(DateTime? value) => value is DateTime day ? ToolFormat.Date(DateOnly.FromDateTime(day)) : null;

    private static DocumentTypeInfo Describe(StaffDocumentType x) => new(x.Id, x.Name, x.Description, x.RequiresExpiryDate, x.SortOrder);

    private static StaffDocumentInfo Describe(StaffDocument x) => new(
        x.Id, x.StaffDocumentTypeId, x.StaffDocumentType?.Name, x.FileMetadata?.FileName, Day(x.ExpiryDate), Day(x.ReminderDate), ToolFormat.Date(x.UploadedDate));
}
