using Lanyard.Application.Services.Features;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Lanyard.API.Controllers
{
    // Endpoints for the iPhone and Android apps (src/Lanyard.Mobile). The apps show the live site, so
    // this is only for what has to work outside a Blazor circuit.
    //
    // Cookie [Authorize], as the app's web view is signed in like any browser. Called by
    // lanyardMobile.js with redirect: 'manual', so a signed-out session gets the login redirect back
    // as an opaque response and the saved copy on the phone is wiped rather than kept.
    [ApiController]
    [Route("api/mobile")]
    [Authorize]
    public class MobileController(
        IRotaService rotaService,
        ICurrentLocationContext locationContext,
        ICompanyFeatureService companyFeatures,
        UserManager<UserProfile> userManager,
        TimeProvider timeProvider,
        ILogger<MobileController> logger) : ControllerBase
    {
        private readonly IRotaService _rotaService = rotaService;
        private readonly ICurrentLocationContext _locationContext = locationContext;
        private readonly ICompanyFeatureService _companyFeatures = companyFeatures;
        private readonly UserManager<UserProfile> _userManager = userManager;
        private readonly TimeProvider _timeProvider = timeProvider;
        private readonly ILogger<MobileController> _logger = logger;

        // The caller's own published shifts for the next six weeks (the same list as My Shifts),
        // which the app keeps on the phone to show when there's no signal. Only ever the signed-in
        // person's shifts: the user id comes from the session, never the request. 404 when the
        // rota module is off where they work, so the app clears its copy.
        [HttpGet("my-shifts")]
        public async Task<IActionResult> GetMyShifts()
        {
            // Personal data: never kept by a browser or proxy cache. The app saves its own copy.
            Response.Headers[HeaderNames.CacheControl] = "no-store";

            string? userId = _userManager.GetUserId(User);

            if (string.IsNullOrEmpty(userId))
            {
                return Unauthorized();
            }

            Result<LocationScope> scope = await _locationContext.GetScopeAsync(User);

            if (!scope.IsSuccess || scope.Data is null || !await HasSchedulingAsync(scope.Data))
            {
                return NotFound();
            }

            DateTime nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
            (DateTime fromUtc, DateTime toUtc) = SavedShifts.Window(nowUtc);

            Result<List<Shift>> shifts = await _rotaService.GetShiftsForUserAsync(userId, fromUtc, toUtc);

            if (!shifts.IsSuccess)
            {
                _logger.LogWarning("Couldn't load saved shifts for {UserId}: {Error}", userId, shifts.Error);
                return StatusCode(StatusCodes.Status500InternalServerError);
            }

            return Ok(SavedShifts.Build(shifts.Data ?? [], nowUtc));
        }

        // My Shifts' RequiresFeature gate, for this endpoint (see PartyDocumentsController for why the
        // location comes from the scope). Admins keep every module, as on the pages.
        private async Task<bool> HasSchedulingAsync(LocationScope scope)
        {
            if (scope.IsAdmin)
            {
                return true;
            }

            return scope.LocationId is int locationId
                && await _companyFeatures.IsEnabledForLocationAsync(locationId, CompanyFeature.StaffScheduling);
        }
    }
}
