using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Identity;

namespace Lanyard.Application.Services.Locations;

// Who may act at a location. Signing in and AI agent keys both ask this, so an agent can never
// reach a location its owner couldn't sign in to.
public static class LocationSignInAccess
{
    // Call before the request has a signed-in user: the location list then covers every company,
    // which is what the choice has to be checked against.
    public static async Task<Result<LoginLocationOption>> CheckAsync(
        UserManager<UserProfile> userManager, ICompanyLocationService companyLocationService, UserProfile user, int? locationId)
    {
        if (locationId is not int id)
        {
            return Result<LoginLocationOption>.Fail("Please select your location.");
        }

        Result<List<LoginLocationOption>> options = await companyLocationService.GetLoginLocationOptionsAsync();
        LoginLocationOption? option = options.IsSuccess ? options.Data!.FirstOrDefault(x => x.LocationId == id) : null;

        if (option is null)
        {
            return Result<LoginLocationOption>.Fail("The selected location is no longer available.");
        }

        bool hasAccess;

        if (await userManager.IsInRoleAsync(user, LanyardRoles.PlatformAdmin))
        {
            hasAccess = true;
        }
        else if (await userManager.IsInRoleAsync(user, "Admin"))
        {
            // Admin is admin of their own company: any location in a company they already
            // belong to, but not the locations of companies they have nothing to do with.
            Result<List<int>> companyIds = await companyLocationService.GetCompanyIdsForUserAsync(user.Id);
            hasAccess = companyIds.IsSuccess && companyIds.Data!.Contains(option.CompanyId);
        }
        else
        {
            Result<bool> member = await companyLocationService.IsUserMemberOfLocationAsync(user.Id, id);
            hasAccess = member.IsSuccess && member.Data;
        }

        return hasAccess
            ? Result<LoginLocationOption>.Ok(option)
            : Result<LoginLocationOption>.Fail("You do not have access to the selected location.");
    }
}
