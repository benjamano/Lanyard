using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services.ApplicationRoles;

public interface IApplicationRolesService
{
    Task<Result<List<ApplicationRole>>> GetAllApplicationRolesAsync();
    Task<Result<List<ApplicationRole>>> GetInactiveApplicationRolesAsync();
    Task<Result<bool>> RestoreRoleAsync(string roleId);
    Task<Result<List<UserProfile>>> GetUsersInRoleAsync(string roleId);
    Task<Result<bool>> CreateNewRoleAsync(string roleName);
    Task<Result<List<string>>> GetUserRoleNamesAsync(string userId);
    Task<Result<List<ApplicationRole>>> GetUserRolesAsync(string userId);
    Task<Result<string>> AssignRoleToUserAsync(string userId, string roleId);
    Task<Result<string>> RemoveRoleFromUserAsync(string userId, string roleId);
    Task<Result<List<string>>> DeleteRoleAsync(string roleId);
}
