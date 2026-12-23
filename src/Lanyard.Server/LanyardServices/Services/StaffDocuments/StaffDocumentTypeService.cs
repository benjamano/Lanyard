using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;

namespace Lanyard.Application.Services.StaffDocuments;

public class StaffDocumentTypeService(IDbContextFactory<ApplicationDbContext> factory) : IStaffDocumentTypeService
{
    private readonly IDbContextFactory<ApplicationDbContext> _factory = factory;

    public async Task<Result<List<StaffDocumentType>>> GetDocumentTypesAsync(int companyId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            List<StaffDocumentType> types = await ctx.StaffDocumentTypes
                .AsNoTracking()
                .TagWith("Active staff document types of a company, for the document type list")
                .TagWithCallSite()
                .Where(x => x.CompanyId == companyId && x.IsActive)
                .OrderBy(x => x.SortOrder)
                .ToListAsync();

            return Result<List<StaffDocumentType>>.Ok(types);
        }
        catch (Exception ex)
        {
            return Result<List<StaffDocumentType>>.Fail($"Failed to retrieve document types: {ex.Message}");
        }
    }

    public async Task<Result<StaffDocumentType>> SaveDocumentTypeAsync(StaffDocumentType documentType)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            if (string.IsNullOrWhiteSpace(documentType.Name))
            {
                return Result<StaffDocumentType>.Fail("A document type name is required.");
            }

            if (documentType.Id == Guid.Empty)
            {
                documentType.Id = Guid.NewGuid();
                documentType.IsActive = true;
                ctx.StaffDocumentTypes.Add(documentType);
            }
            else
            {
                StaffDocumentType? existing = await ctx.StaffDocumentTypes
                    .TagWith("Staff document type being edited, by id and company")
                    .TagWithCallSite()
                    .FirstOrDefaultAsync(x => x.Id == documentType.Id && x.CompanyId == documentType.CompanyId);

                if (existing is null)
                {
                    return Result<StaffDocumentType>.Fail("Document type not found.");
                }

                existing.Name = documentType.Name;
                existing.Description = documentType.Description;
                existing.RequiresExpiryDate = documentType.RequiresExpiryDate;
                existing.SortOrder = documentType.SortOrder;
            }

            await ctx.SaveChangesAsync();

            return Result<StaffDocumentType>.Ok(documentType);
        }
        catch (Exception ex)
        {
            return Result<StaffDocumentType>.Fail($"Failed to save document type: {ex.Message}");
        }
    }

    public async Task<Result<bool>> DeactivateDocumentTypeAsync(Guid documentTypeId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            StaffDocumentType? documentType = await ctx.StaffDocumentTypes.TagWith("Staff document type being deactivated, by id").TagWithCallSite().FirstOrDefaultAsync(x => x.Id == documentTypeId);

            if (documentType is null)
            {
                return Result<bool>.Fail("Document type not found.");
            }

            documentType.IsActive = false;

            await ctx.SaveChangesAsync();

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail($"Failed to deactivate document type: {ex.Message}");
        }
    }
}
