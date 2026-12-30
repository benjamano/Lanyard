using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;

namespace Lanyard.Application.Services;

/// <summary>Who did what on kiosk screens staff sign in on.</summary>
public interface IKioskSignInLogService
{
    // Notes down something that was just done on the screen, by the person whose sign-in it is or, with
    // none, by nobody signed in. Never fails: what was done stands either way. With merge, it isn't
    // written again when it was the last thing done there a few minutes ago (a volume being dragged).
    Task RecordAsync(KioskScreenKey screen, int companyId, Guid? signInId, string what, bool merge = false);

    // For an Admin of the kiosk's company. With atOrBeforeUtc, what happened up to then.
    Task<Result<KioskSignInLog>> GetAsync(Guid clientId, int take = 10, DateTime? atOrBeforeUtc = null);

    // Signs out whoever the Admin saw signed in. Fine if they have gone since.
    Task<Result<bool>> SignOutAsync(Guid clientId, Guid signInId);
}
