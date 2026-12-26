using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;

namespace Lanyard.Application.Services;

// Whether a signed-out screen may show what a widget keeps for staff, such as children's names.
public interface IKioskPlaceService
{
    // True when the viewer token proves the screen really is this kiosk, and the kiosk and the widget
    // both belong to the company and are both set to this location. Where either has no location set,
    // only a company's one location can be meant. Every doubt is false.
    Task<bool> IsAtAsync(Guid clientId, string? viewerToken, int companyId, int? widgetLocationId, int locationId);
}

public class KioskPlaceService(IDbContextFactory<ApplicationDbContext> factory, IVideoStreamTokenService tokens) : IKioskPlaceService
{
    public async Task<bool> IsAtAsync(Guid clientId, string? viewerToken, int companyId, int? widgetLocationId, int locationId)
    {
        if (!tokens.ValidateViewerToken(clientId, viewerToken))
        {
            return false;
        }

        await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

        Client? kiosk = await ctx.Clients
            .AsNoTracking()
            .TagWith("The kiosk asking for what a widget keeps for staff, if it belongs to this company")
            .TagWithCallSite()
            .FirstOrDefaultAsync(x => x.Id == clientId && x.CompanyId == companyId);

        if (kiosk is null)
        {
            return false;
        }

        if (widgetLocationId is int widgetLocation && kiosk.LocationId is int kioskLocation)
        {
            return widgetLocation == locationId && kioskLocation == locationId;
        }

        List<int> locations = await ctx.Locations
            .AsNoTracking()
            .TagWith("Whether a company has only one active location, for what a kiosk may show")
            .TagWithCallSite()
            .Where(x => x.CompanyId == companyId && x.IsActive)
            .OrderBy(x => x.Id)
            .Select(x => x.Id)
            .Take(2)
            .ToListAsync();

        return locations is [int only]
            && only == locationId
            && (widgetLocationId ?? only) == only
            && (kiosk.LocationId ?? only) == only;
    }
}
