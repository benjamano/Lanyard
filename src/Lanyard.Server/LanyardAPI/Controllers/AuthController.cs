using Lanyard.Application.Services.Demo;
using Microsoft.Extensions.Options;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Email;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.MobileApp;
using Lanyard.Application.Services.Notifications;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.Security.Claims;
using System.Text.Encodings.Web;

namespace Lanyard.API.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [EnableRateLimiting("ip-fixed")]
    public class AuthController : ControllerBase
    {
        private readonly UserManager<UserProfile> _userManager;
        private readonly SignInManager<UserProfile> _signInManager;
        private readonly ICompanyLocationService _companyLocationService;
        private readonly IEmailService _emailService;
        private readonly ILogger<AuthController> _logger;
        private readonly IAntiforgery _antiforgery;
        private readonly IOptions<DemoOptions> _demoOptions;
        private readonly IDemoDirectory _demoDirectory;
        private readonly IPushSubscriptionService _pushSubscriptionService;
        private readonly IPasskeyService _passkeyService;
        private readonly ILoginAttemptThrottle _loginThrottle;

        // One message for every failed password sign-in: unknown username, wrong password, a locked
        // account, or too many tries from this address. Separate messages told anyone which usernames
        // were real (only a real account can be locked). The second sentence is there so someone who
        // really is locked out knows to wait rather than keep retrying.
        internal const string SignInFailedMessage = "Invalid username or password. After several failed attempts, sign-in is paused for 15 minutes.";

        public AuthController(
            UserManager<UserProfile> userManager,
            SignInManager<UserProfile> signInManager,
            ICompanyLocationService companyLocationService,
            IEmailService emailService,
            ILogger<AuthController> logger,
            IAntiforgery antiforgery,
            IPushSubscriptionService pushSubscriptionService,
            IOptions<DemoOptions> demoOptions,
            IDemoDirectory demoDirectory,
            IPasskeyService passkeyService,
            ILoginAttemptThrottle loginThrottle)
        {
            _passkeyService = passkeyService;
            _loginThrottle = loginThrottle;
            _demoOptions = demoOptions;
            _demoDirectory = demoDirectory;
            _userManager = userManager;
            _signInManager = signInManager;
            _companyLocationService = companyLocationService;
            _emailService = emailService;
            _logger = logger;
            _antiforgery = antiforgery;
            _pushSubscriptionService = pushSubscriptionService;
        }

        [HttpPost("login")]
        public async Task<IActionResult> Login([FromBody] LoginDto dto)
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            SignInAttemptResult attempt = await AttemptPasswordSignInAsync(dto.Username, dto.Password, dto.RememberMe, dto.LocationId);

            switch (attempt.Kind)
            {
                case SignInOutcomeKind.RequiresTwoFactor:
                    return Unauthorized(new { message = "Two-factor authentication is required.", requiresTwoFactor = true });

                case SignInOutcomeKind.LocationError:
                    return Unauthorized(new { message = attempt.Error });

                case SignInOutcomeKind.Success:
                    await _signInManager.SignInWithClaimsAsync(attempt.User!, dto.RememberMe, attempt.Claims!);
                    UserCultureCookie.Append(Response, attempt.User!.PreferredCulture);
                    return Ok(new { message = "Login successful", username = attempt.User!.UserName });

                default:
                    return Unauthorized(new { message = SignInFailedMessage });
            }
        }

        [HttpPost("login-form")]
        [Consumes("application/x-www-form-urlencoded")]
        public async Task<IActionResult> LoginForm([FromForm] string username, [FromForm] string password, [FromForm] bool rememberMe = false, [FromForm] string? returnUrl = null, [FromForm] int? locationId = null, [FromForm] int? company = null)
        {
            if (IsCrossSiteFormPost())
            {
                return Redirect(BuildLoginErrorRedirect(CrossSiteFormMessage, company));
            }

            SignInAttemptResult attempt = await AttemptPasswordSignInAsync(username, password, rememberMe, locationId);

            switch (attempt.Kind)
            {
                case SignInOutcomeKind.RequiresTwoFactor:
                    return Redirect($"/login/verify-2fa{BuildTwoFactorRedirectQuery(rememberMe, returnUrl, locationId, company)}");

                case SignInOutcomeKind.LocationError:
                    SignInRetryCookie.Append(Response, username, locationId);
                    return Redirect(BuildLoginErrorRedirect(attempt.Error!, company, returnUrl, keepRetry: true));

                case SignInOutcomeKind.Success:
                    await _signInManager.SignInWithClaimsAsync(attempt.User!, rememberMe, attempt.Claims!);
                    UserCultureCookie.Append(Response, attempt.User!.PreferredCulture);
                    SignInRetryCookie.Clear(Response);

                    return Redirect(AfterSignInRedirect(returnUrl));

                default:
                    // The form comes back with the username and location still in it (never the password).
                    SignInRetryCookie.Append(Response, username, locationId);
                    return Redirect(BuildLoginErrorRedirect(SignInFailedMessage, company, returnUrl, keepRetry: true));
            }
        }

        [EnableRateLimiting("ip-fixed")]
        [HttpPost("verify-2fa-form")]
        [Consumes("application/x-www-form-urlencoded")]
        public async Task<IActionResult> VerifyTwoFactorForm(
            [FromForm] string code,
            [FromForm] string provider,
            [FromForm] string? rememberMachine = null,
            [FromForm] bool rememberMe = false,
            [FromForm] string? returnUrl = null,
            [FromForm] int? locationId = null,
            [FromForm] int? company = null)
        {
            // FluentCheckbox posts as a native HTML checkbox: present with browser-default value "on"
            // when checked, and absent entirely when unchecked - not a "true"/"false" bool the model
            // binder understands, so bind it as a string and use standard checkbox presence semantics.
            bool rememberMachineChecked = !string.IsNullOrEmpty(rememberMachine);

            if (IsCrossSiteFormPost())
            {
                return Redirect(BuildLoginErrorRedirect(CrossSiteFormMessage, company));
            }

            UserProfile? user = await _signInManager.GetTwoFactorAuthenticationUserAsync();

            if (user is null)
            {
                return Redirect(BuildLoginErrorRedirect("Your session expired. Please sign in again.", company));
            }

            // Checked before the code, not only after a wrong one (Security Issue 9.11): otherwise a
            // locked-out account could still sign in with a correct guess, and lockout would never
            // stop anyone guessing - only the per-IP rate limit would. Same order as the passkey path.
            if (await _userManager.IsLockedOutAsync(user) || !await _signInManager.CanSignInAsync(user))
            {
                string lockedQuery = BuildTwoFactorRedirectQuery(rememberMe, returnUrl, locationId, company);
                return Redirect($"/login/verify-2fa{lockedQuery}&error={Uri.EscapeDataString("Account temporarily locked due to repeated failed attempts. Try again later.")}");
            }

            bool isValid = provider == "RecoveryCode"
                ? (await _userManager.RedeemTwoFactorRecoveryCodeAsync(user, code)).Succeeded
                : await _userManager.VerifyTwoFactorTokenAsync(user, provider, code);

            if (!isValid)
            {
                await _userManager.AccessFailedAsync(user);

                string message = await _userManager.IsLockedOutAsync(user)
                    ? "Account temporarily locked due to repeated failed attempts. Try again later."
                    : "Invalid or expired code.";

                string query = BuildTwoFactorRedirectQuery(rememberMe, returnUrl, locationId, company, provider);
                return Redirect($"/login/verify-2fa{query}&error={Uri.EscapeDataString(message)}");
            }

            await _userManager.ResetAccessFailedCountAsync(user);

            List<Claim> extraClaims = [];
            (bool locationOk, string? locationError) = await ValidateAndBuildLocationClaimsAsync(user, locationId, extraClaims);

            if (!locationOk)
            {
                await _signInManager.SignOutAsync();
                return Redirect(BuildLoginErrorRedirect(locationError!, company));
            }

            if (rememberMachineChecked)
            {
                await _signInManager.RememberTwoFactorClientAsync(user);
            }

            await _signInManager.SignInWithClaimsAsync(user, rememberMe, extraClaims);
            UserCultureCookie.Append(Response, user.PreferredCulture);
            SignInRetryCookie.Clear(Response);
            await HttpContext.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);

            return Redirect(AfterSignInRedirect(returnUrl));
        }

        [EnableRateLimiting("ip-fixed")]
        [HttpPost("resend-2fa-code")]
        [Consumes("application/x-www-form-urlencoded")]
        public async Task<IActionResult> ResendTwoFactorCodeForm(
            [FromForm] bool rememberMe = false,
            [FromForm] string? returnUrl = null,
            [FromForm] int? locationId = null,
            [FromForm] int? company = null)
        {
            if (IsCrossSiteFormPost())
            {
                return Redirect(BuildLoginErrorRedirect(CrossSiteFormMessage, company));
            }

            UserProfile? user = await _signInManager.GetTwoFactorAuthenticationUserAsync();

            if (user is null)
            {
                return Redirect(BuildLoginErrorRedirect("Your session expired. Please sign in again.", company));
            }

            string code = await _userManager.GenerateTwoFactorTokenAsync(user, TokenOptions.DefaultEmailProvider);
            Result<bool> sendResult = await _emailService.SendTwoFactorCodeEmailAsync(user, code);

            string query = BuildTwoFactorRedirectQuery(rememberMe, returnUrl, locationId, company, TokenOptions.DefaultEmailProvider);

            if (!sendResult.IsSuccess)
            {
                _logger.LogWarning("Failed to send 2FA code email to {UserId}: {Error}", user.Id, sendResult.Error);
                return Redirect($"/login/verify-2fa{query}&error={Uri.EscapeDataString("Couldn't send the code. Try again.")}");
            }

            return Redirect($"/login/verify-2fa{query}&sent=true");
        }

        // ---- Passkeys: sign in with Face ID, Touch ID or an Android fingerprint/face unlock ----
        //
        // Each WebAuthn ceremony is two requests: the server hands the browser options containing a
        // random challenge, the phone checks it's the owner and signs the challenge, and the browser
        // sends the result back. Identity keeps the challenge between the two in an encrypted cookie,
        // which is why these live here rather than in a service. Storing, listing and removing
        // passkeys is IPasskeyService's job.

        // Step 1 of adding a passkey to the signed-in account (Account Management).
        [Authorize]
        [HttpPost("passkey/creation-options")]
        public async Task<IActionResult> PasskeyCreationOptions()
        {
            UserProfile? user = await _userManager.GetUserAsync(User);

            if (user is null)
            {
                return Unauthorized(new { message = "Please sign in again." });
            }

            Result<bool> canAdd = await _passkeyService.CanAddPasskeyAsync(user.Id);

            if (!canAdd.IsSuccess)
            {
                return BadRequest(new { message = canAdd.Error });
            }

            string userName = user.UserName ?? user.Email ?? user.Id;
            string displayName = user.GetName();

            PasskeyUserEntity userEntity = new()
            {
                Id = user.Id,
                Name = userName,
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? userName : displayName
            };

            string optionsJson = await _signInManager.MakePasskeyCreationOptionsAsync(userEntity);

            return Content(optionsJson, "application/json");
        }

        // Step 2 of adding a passkey: verify what the phone created and store it.
        // [FromBody] JSON rather than a form post: a cross-site page can't send application/json
        // without a CORS preflight this app never grants, so this can't be forged from elsewhere.
        [Authorize]
        [HttpPost("passkey/register")]
        public async Task<IActionResult> RegisterPasskey([FromBody] PasskeyCredentialDto dto)
        {
            UserProfile? user = await _userManager.GetUserAsync(User);

            if (user is null)
            {
                return Unauthorized(new { message = "Please sign in again." });
            }

            PasskeyAttestationResult attestation = await _signInManager.PerformPasskeyAttestationAsync(dto.CredentialJson);

            if (!attestation.Succeeded)
            {
                _logger.LogWarning(attestation.Failure, "Passkey registration for {UserId} failed verification: {Error}", user.Id, attestation.Failure?.Message);
                return BadRequest(new { message = "Your device's passkey couldn't be verified. Please try again." });
            }

            // The options were made for whoever was signed in at step 1. Guard against the account
            // having changed in between (signed out and back in as someone else in another tab).
            if (attestation.UserEntity.Id != user.Id)
            {
                _logger.LogWarning("Passkey registration for {UserId} was started by a different account ({OtherUserId})", user.Id, attestation.UserEntity.Id);
                return BadRequest(new { message = "You signed in as someone else while adding the passkey. Please try again." });
            }

            Result<string> saved = await _passkeyService.SavePasskeyAsync(user.Id, attestation.Passkey, Request.Headers.UserAgent.ToString());

            if (!saved.IsSuccess)
            {
                return BadRequest(new { message = saved.Error });
            }

            return Ok(new { message = "Passkey added", name = saved.Data });
        }

        // Step 1 of signing in with a passkey, from the login page.
        // Anonymous by necessity - the person isn't signed in yet. It names no user, so the options
        // carry no list of credential ids that would reveal who has an account; the phone offers
        // whichever passkeys it holds for this site. All it hands out is a fresh random challenge,
        // whose matching state stays in an encrypted cookie on this browser.
        [AllowAnonymous]
        [HttpPost("passkey/request-options")]
        public async Task<IActionResult> PasskeyRequestOptions()
        {
            string optionsJson = await _signInManager.MakePasskeyRequestOptionsAsync(null);

            return Content(optionsJson, "application/json");
        }

        // Step 2 of signing in with a passkey. A form post, like login-form, so the browser follows
        // the redirect with the new cookie. The login page still picks the location first, and
        // the same location checks apply as for a password.
        //
        // No 2FA code afterwards: the passkey is something the person has (their phone), and
        // UserVerificationRequirement = "required" means the phone checked their face, fingerprint
        // or device PIN first - that's already two factors.
        [AllowAnonymous]
        [HttpPost("passkey-login-form")]
        [Consumes("application/x-www-form-urlencoded")]
        public async Task<IActionResult> PasskeyLoginForm(
            [FromForm] string credentialJson,
            [FromForm] bool rememberMe = false,
            [FromForm] string? returnUrl = null,
            [FromForm] int? locationId = null,
            [FromForm] int? company = null)
        {
            if (IsCrossSiteFormPost())
            {
                return Redirect(BuildLoginErrorRedirect(CrossSiteFormMessage, company));
            }

            PasskeyAssertionResult<UserProfile> assertion;

            try
            {
                assertion = await _signInManager.PerformPasskeyAssertionAsync(credentialJson);
            }
            catch (InvalidOperationException ex)
            {
                // No challenge cookie to check against - it expired, or the request didn't come
                // from our login page.
                _logger.LogWarning("Passkey sign-in had no matching challenge: {Error}", ex.Message);
                return Redirect(BuildLoginErrorRedirect("Your sign-in timed out. Please try again.", company));
            }

            if (!assertion.Succeeded || assertion.User is null)
            {
                _logger.LogWarning(assertion.Failure, "Passkey sign-in failed verification: {Error}", assertion.Failure?.Message);
                return Redirect(BuildLoginErrorRedirect("That passkey wasn't recognised. If you've removed it from your account, sign in with your password instead.", company));
            }

            UserProfile user = assertion.User;

            if (await _userManager.IsLockedOutAsync(user))
            {
                return Redirect(BuildLoginErrorRedirect("Account temporarily locked due to repeated failed attempts. Try again later.", company));
            }

            if (!await _signInManager.CanSignInAsync(user))
            {
                return Redirect(BuildLoginErrorRedirect("Invalid username or password", company));
            }

            // Stores the updated signature counter, which is how a cloned authenticator gets noticed.
            IdentityResult updated = await _userManager.AddOrUpdatePasskeyAsync(user, assertion.Passkey);

            if (!updated.Succeeded)
            {
                _logger.LogWarning("Couldn't update the passkey for {UserId} after sign-in: {Error}", user.Id, string.Join(" ", updated.Errors.Select(x => x.Description)));
            }

            List<Claim> extraClaims = [];
            (bool locationOk, string? locationError) = await ValidateAndBuildLocationClaimsAsync(user, locationId, extraClaims);

            if (!locationOk)
            {
                return Redirect(BuildLoginErrorRedirect(locationError!, company));
            }

            await _userManager.ResetAccessFailedCountAsync(user);
            await _signInManager.SignInWithClaimsAsync(user, rememberMe, extraClaims);
            UserCultureCookie.Append(Response, user.PreferredCulture);
            SignInRetryCookie.Clear(Response);

            _logger.LogInformation("{UserId} signed in with a passkey", user.Id);

            return Redirect(AfterSignInRedirect(returnUrl));
        }

        // Signing out is a state change, so it must not happen on a GET. The kiosk text widget
        // renders stored rich text through Ganss.Xss, whose default allow-list permits <img> - so
        // before this, an <img src="/api/auth/logout"> saved into a widget would sign out every
        // person who looked at that dashboard. Link prefetchers and mail scanners hitting the same
        // URL had the same effect. SameSite=Lax stops the cross-site version of that, but not the
        // same-origin one, which is the one that actually applied here.
        // Validated through IAntiforgery directly rather than with [ValidateAntiForgeryToken]:
        // that attribute resolves ValidateAntiforgeryTokenAuthorizationFilter out of DI, and this
        // app calls AddControllers() rather than AddControllersWithViews(), so the MVC
        // ViewFeatures services backing it are never registered - the attribute throws
        // "No service for type ... ValidateAntiforgeryTokenAuthorizationFilter" at request time
        // instead of validating anything.
        [EnableRateLimiting("ip-fixed")]
        [HttpPost("logout")]
        public async Task<IActionResult> Logout([FromForm] string? returnUrl = null, [FromForm(Name = PushSignOut.EndpointField)] string? pushEndpoint = null)
        {
            try
            {
                await _antiforgery.ValidateRequestAsync(HttpContext);
            }
            catch (AntiforgeryValidationException ex)
            {
                _logger.LogWarning("Rejected a sign-out POST with an invalid antiforgery token: {Error}", ex.Message);

                return BadRequest("Invalid or missing antiforgery token.");
            }

            // This browser's push subscription goes with the session (see PushSignOut).
            string? userId = User.FindFirstValue(ClaimTypes.NameIdentifier);

            if (!string.IsNullOrEmpty(pushEndpoint) && !string.IsNullOrEmpty(userId))
            {
                Result<bool> removed = await _pushSubscriptionService.RemoveAsync(userId, pushEndpoint);

                if (!removed.IsSuccess)
                {
                    _logger.LogWarning("Couldn't remove the push subscription for {UserId} at sign-out: {Error}", userId, removed.Error);
                }
            }

            await _signInManager.SignOutAsync();

            return RedirectAfterSignOut(returnUrl);
        }

        // Deliberately does NOT sign anyone out. It renders a form that posts back to the action
        // above, so the sign-out only happens once something has actually submitted it. An <img>
        // tag pointing here just receives HTML it can't render, and a prefetcher fetches the markup
        // without running the script - neither ends a session.
        //
        // Kept as a GET endpoint rather than deleted because every caller navigates here by URL
        // (the nav items, /logout, and the auto-logout timer via /HandleLogout), and a browser
        // navigation is a GET. The redirect is the same one the POST performs, so from the user's
        // side the extra hop is invisible.
        [HttpGet("logout")]
        public IActionResult LogoutGet([FromQuery] string? returnUrl = null, [FromQuery] bool keepNotifications = false)
        {
            AntiforgeryTokenSet tokens = _antiforgery.GetAndStoreTokens(HttpContext);

            string safeReturnUrl = !string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)
                ? returnUrl
                : string.Empty;

            HtmlEncoder encoder = HtmlEncoder.Default;

            // The <noscript> submit button is the fallback: without it, a browser with scripting
            // disabled would sit on this page with no way forward.
            string html = $"""
                <!DOCTYPE html>
                <html lang="en">
                <head>
                    <meta charset="utf-8" />
                    <title>Signing you out&hellip;</title>
                    <meta name="robots" content="noindex" />
                </head>
                <body>
                    <form id="signOutForm" method="post" action="/api/auth/logout">
                        <input type="hidden" name="{encoder.Encode(tokens.FormFieldName)}" value="{encoder.Encode(tokens.RequestToken ?? string.Empty)}" />
                        <input type="hidden" name="returnUrl" value="{encoder.Encode(safeReturnUrl)}" />
                        {PushSignOut.HiddenField}
                        <noscript>
                            <p>Signing you out.</p>
                            <button type="submit">Continue</button>
                        </noscript>
                    </form>
                    {(keepNotifications ? PushSignOut.TimedOutSubmitScript("signOutForm") : PushSignOut.SubmitScript("signOutForm"))}
                </body>
                </html>
                """;

            return Content(html, "text/html; charset=utf-8");
        }

        // The homepage's "Explore as admin / manager / staff" buttons land here. Like the sign-out
        // GET above, this only renders a self-submitting form: signing in is a state change, so it
        // happens on the POST, behind an antiforgery token - otherwise any site could quietly sign a
        // visitor in to the demo (login CSRF).
        [EnableRateLimiting("ip-fixed")]
        [HttpGet("demo-login")]
        public IActionResult DemoLoginGet([FromQuery] string? role)
        {
            if (!_demoOptions.Value.Enabled || DemoAccounts.UserIdForRole(role) is null)
            {
                return NotFound();
            }

            AntiforgeryTokenSet tokens = _antiforgery.GetAndStoreTokens(HttpContext);
            HtmlEncoder encoder = HtmlEncoder.Default;

            string html = $"""
                <!DOCTYPE html>
                <html lang="en">
                <head>
                    <meta charset="utf-8" />
                    <title>Opening the demo&hellip;</title>
                    <meta name="robots" content="noindex" />
                </head>
                <body>
                    <form id="demoLoginForm" method="post" action="/api/auth/demo-login">
                        <input type="hidden" name="{encoder.Encode(tokens.FormFieldName)}" value="{encoder.Encode(tokens.RequestToken ?? string.Empty)}" />
                        <input type="hidden" name="role" value="{encoder.Encode(role!)}" />
                        <noscript>
                            <p>Opening the Lanyard demo.</p>
                            <button type="submit">Continue</button>
                        </noscript>
                    </form>
                    {PushSignOut.PlainSubmitScript("demoLoginForm")}
                </body>
                </html>
                """;

            return Content(html, "text/html; charset=utf-8");
        }

        [EnableRateLimiting("ip-fixed")]
        [HttpPost("demo-login")]
        [Consumes("application/x-www-form-urlencoded")]
        public async Task<IActionResult> DemoLogin([FromForm] string? role)
        {
            if (!_demoOptions.Value.Enabled)
            {
                return NotFound();
            }

            try
            {
                await _antiforgery.ValidateRequestAsync(HttpContext);
            }
            catch (AntiforgeryValidationException ex)
            {
                _logger.LogWarning("Rejected a demo login with an invalid antiforgery token: {Error}", ex.Message);

                return BadRequest("Invalid or missing antiforgery token.");
            }

            string? userId = DemoAccounts.UserIdForRole(role);
            UserProfile? user = userId is null ? null : await _userManager.FindByIdAsync(userId);
            (int LocationId, int CompanyId)? location = user is null ? null : await _demoDirectory.GetLoginLocationAsync(user.Id);

            if (user is null || location is null)
            {
                _logger.LogWarning("Demo login for role {Role} failed: the demo company hasn't been seeded", role);

                return Redirect(BuildLoginErrorRedirect("The demo isn't available right now. Please try again later.", null));
            }

            // Whoever was signed in before (a real account, or another demo role) is signed out first.
            await _signInManager.SignOutAsync();

            List<Claim> claims =
            [
                new Claim(LocationClaimTypes.LocationId, location.Value.LocationId.ToString()),
                new Claim(LocationClaimTypes.CompanyId, location.Value.CompanyId.ToString()),
            ];

            // Never persistent: the demo session ends with the browser.
            await _signInManager.SignInWithClaimsAsync(user, isPersistent: false, claims);
            UserCultureCookie.Append(Response, user.PreferredCulture);
            SignInRetryCookie.Clear(Response);

            _logger.LogInformation("Demo login as {Role} ({UserId})", role, user.Id);

            return Redirect("/");
        }

        // With a returnUrl (the idle auto-logout passes the page it was on) the login page offers to
        // take them straight back. Otherwise - someone pressing Log out, demo or not - they land on the
        // public homepage, which has its own Log in button.
        private IActionResult RedirectAfterSignOut(string? returnUrl)
        {
            if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl))
            {
                return Redirect($"/login?returnUrl={Uri.EscapeDataString(returnUrl)}");
            }

            return Redirect("/");
        }

        // Locked-out accounts and throttled addresses come back as InvalidCredentials: see SignInFailedMessage.
        private enum SignInOutcomeKind
        {
            InvalidCredentials,
            RequiresTwoFactor,
            LocationError,
            Success
        }

        private record SignInAttemptResult(SignInOutcomeKind Kind, UserProfile? User = null, string? Error = null, List<Claim>? Claims = null);

        private async Task<SignInAttemptResult> AttemptPasswordSignInAsync(string username, string password, bool rememberMe, int? locationId)
        {
            username ??= string.Empty;
            System.Net.IPAddress? remoteIp = HttpContext.Connection.RemoteIpAddress;

            // Before the password is checked, so attempts from an address that has already failed
            // too often don't count towards the account's lockout (see LoginAttemptThrottle).
            if (_loginThrottle.IsThrottled(remoteIp, username))
            {
                return new SignInAttemptResult(SignInOutcomeKind.InvalidCredentials);
            }

            UserProfile? user = await FindUserByUsernameOrEmailAsync(username);

            if (user is null)
            {
                // Hash the password anyway, so an unknown username takes as long to answer as a real one.
                _userManager.PasswordHasher.VerifyHashedPassword(new UserProfile(), TimingHash.Value, password ?? string.Empty);
                _loginThrottle.RecordFailure(remoteIp, username);
                return new SignInAttemptResult(SignInOutcomeKind.InvalidCredentials);
            }

            Microsoft.AspNetCore.Identity.SignInResult result = await _signInManager.PasswordSignInAsync(
                user,
                password ?? string.Empty,
                rememberMe,
                lockoutOnFailure: true);

            if (result.IsLockedOut)
            {
                _logger.LogWarning("Sign-in refused for {UserId} from {RemoteIp}: the account is locked out", user.Id, remoteIp?.ToString() ?? "unknown");
                _loginThrottle.RecordFailure(remoteIp, username);
                return new SignInAttemptResult(SignInOutcomeKind.InvalidCredentials);
            }

            if (result.RequiresTwoFactor)
            {
                _loginThrottle.RecordSuccess(remoteIp, username);
                return new SignInAttemptResult(SignInOutcomeKind.RequiresTwoFactor, user);
            }

            if (!result.Succeeded)
            {
                _loginThrottle.RecordFailure(remoteIp, username);
                return new SignInAttemptResult(SignInOutcomeKind.InvalidCredentials);
            }

            _loginThrottle.RecordSuccess(remoteIp, username);

            List<Claim> extraClaims = [];
            (bool locationOk, string? locationError) = await ValidateAndBuildLocationClaimsAsync(user, locationId, extraClaims);

            if (!locationOk)
            {
                await _signInManager.SignOutAsync();
                return new SignInAttemptResult(SignInOutcomeKind.LocationError, user, locationError);
            }

            return new SignInAttemptResult(SignInOutcomeKind.Success, user, Claims: extraClaims);
        }

        private static string BuildTwoFactorRedirectQuery(bool rememberMe, string? returnUrl, int? locationId, int? companyId, string? way = null)
        {
            List<string> parts = [$"rememberMe={(rememberMe ? "true" : "false")}"];

            if (!string.IsNullOrEmpty(returnUrl))
            {
                parts.Add($"returnUrl={Uri.EscapeDataString(returnUrl)}");
            }

            if (locationId.HasValue)
            {
                parts.Add($"locationId={locationId.Value}");
            }

            if (companyId.HasValue)
            {
                parts.Add($"company={companyId.Value}");
            }

            // Which kind of code the page opens on. Only ever one of the three it knows.
            if (TwoFactorWay.Known(way) is string knownWay)
            {
                parts.Add($"{TwoFactorWay.QueryName}={knownWay}");
            }

            return "?" + string.Join("&", parts);
        }

        private const string CrossSiteFormMessage = "Please sign in from the Lanyard sign-in page.";

        // Login CSRF defence for the sign-in form posts (Security Issue 9.14). A page on another
        // site could otherwise post a form here and sign the victim in to the attacker's account.
        // These forms are posted from the interactive login page, which has no antiforgery token to
        // carry, so the browser's own Origin header is checked instead (OWASP's "verify origin with
        // standard headers"): every browser sends it on a cross-site form POST. Referer is the
        // fallback; a request with neither (not a browser) is let through, since a CSRF needs a
        // victim's browser to send it. Host only, not scheme, because TLS ends at the proxy.
        private bool IsCrossSiteFormPost()
        {
            string expectedHost = Request.Host.Value ?? string.Empty;

            string? origin = Request.Headers.Origin.ToString();

            if (!string.IsNullOrEmpty(origin))
            {
                return origin == "null"
                    || !Uri.TryCreate(origin, UriKind.Absolute, out Uri? originUri)
                    || !string.Equals(originUri.Authority, expectedHost, StringComparison.OrdinalIgnoreCase);
            }

            string? referer = Request.Headers.Referer.ToString();

            if (!string.IsNullOrEmpty(referer))
            {
                return !Uri.TryCreate(referer, UriKind.Absolute, out Uri? refererUri)
                    || !string.Equals(refererUri.Authority, expectedHost, StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        // Where a successful sign-in goes: the return URL if it's local, else Home. The store app's first
        // sign-in on a phone goes through the welcome screens first (see LanyardAppWelcome).
        private string AfterSignInRedirect(string? returnUrl)
        {
            string? localReturnUrl = !string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl) ? returnUrl : null;
            string destination = LanyardAppWelcome.AfterSignIn(Request.Headers.UserAgent.ToString(), LanyardAppWelcome.HasBeenWelcomed(Request), localReturnUrl);

            if (destination.StartsWith(LanyardAppWelcome.WelcomePath, StringComparison.Ordinal))
            {
                LanyardAppWelcome.MarkWelcomed(Response);
            }

            return destination;
        }

        // keepRetry is for the password form's own failures, which have just stored the username
        // and location to put back. Every other failure (a passkey, an expired two-step code)
        // removes them, so a later error never fills the form with an earlier attempt's details.
        private string BuildLoginErrorRedirect(string error, int? companyId, string? returnUrl = null, bool keepRetry = false)
        {
            if (!keepRetry)
            {
                SignInRetryCookie.Clear(Response);
            }

            string query = $"error={Uri.EscapeDataString(error)}";

            if (companyId.HasValue)
            {
                query += $"&company={companyId.Value}";
            }

            // Kept across a failed attempt, so the retry still lands where the person was going.
            // Only a path on this site; the sign-in checks it again before using it.
            if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl))
            {
                query += $"&returnUrl={Uri.EscapeDataString(returnUrl)}";
            }

            return $"/login?{query}";
        }

        private async Task<(bool ok, string? error)> ValidateAndBuildLocationClaimsAsync(UserProfile user, int? locationId, List<Claim> claims)
        {
            if (locationId is null)
            {
                return (false, "Please select your location.");
            }

            // Runs before the new cookie exists, so this request is anonymous and the list covers
            // every company - which is what we need to check the choice against.
            Result<List<LoginLocationOption>> optionsResult = await _companyLocationService.GetLoginLocationOptionsAsync();
            LoginLocationOption? option = optionsResult.IsSuccess
                ? optionsResult.Data!.FirstOrDefault(x => x.LocationId == locationId.Value)
                : null;

            if (option is null)
            {
                return (false, "The selected location is no longer available.");
            }

            bool hasAccess;

            if (await _userManager.IsInRoleAsync(user, LanyardRoles.PlatformAdmin))
            {
                hasAccess = true;
            }
            else if (await _userManager.IsInRoleAsync(user, "Admin"))
            {
                // Admin is admin of their own company: any location in a company they already
                // belong to, but not the locations of companies they have nothing to do with.
                Result<List<int>> userCompanyIds = await _companyLocationService.GetCompanyIdsForUserAsync(user.Id);
                hasAccess = userCompanyIds.IsSuccess && userCompanyIds.Data!.Contains(option.CompanyId);
            }
            else
            {
                Result<bool> membershipResult = await _companyLocationService.IsUserMemberOfLocationAsync(user.Id, locationId.Value);
                hasAccess = membershipResult.IsSuccess && membershipResult.Data;
            }

            if (!hasAccess)
            {
                return (false, "You do not have access to the selected location.");
            }

            claims.Add(new Claim(LocationClaimTypes.LocationId, locationId.Value.ToString()));
            claims.Add(new Claim(LocationClaimTypes.CompanyId, option.CompanyId.ToString()));

            return (true, null);
        }

        // A real hash of a throwaway password, made once, for the unknown-username path above.
        private static readonly Lazy<string> TimingHash = new(() =>
            new PasswordHasher<UserProfile>().HashPassword(new UserProfile(), Guid.NewGuid().ToString()));

        private async Task<UserProfile?> FindUserByUsernameOrEmailAsync(string identifier)
        {
            return await _userManager.FindByNameAsync(identifier)
                ?? await _userManager.FindByEmailAsync(identifier);
        }
    }
}
