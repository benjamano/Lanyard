using Lanyard.Application.Services.MobileApp;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Lanyard.API.Controllers
{
    // The files Android and iPhone fetch from the site to confirm the Lanyard app belongs to it (see
    // MobileAppOptions). Anonymous by necessity: the phone's operating system fetches them, not a
    // signed-in user. They only ever say which app may open this site's links.
    [AllowAnonymous]
    public class MobileAppLinksController(IOptions<MobileAppOptions> options) : ControllerBase
    {
        private readonly MobileAppOptions _options = options.Value;

        [HttpGet("/.well-known/assetlinks.json")]
        public IActionResult AndroidAssetLinks()
        {
            List<string> fingerprints = _options.AndroidCertFingerprints
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim().ToUpperInvariant())
                .ToList();

            if (fingerprints.Count == 0)
            {
                return NotFound();
            }

            // handle_all_urls: links open in the app. get_login_creds: it shares this site's saved
            // passwords and passkeys.
            return Ok(new[]
            {
                new
                {
                    relation = new[] { "delegate_permission/common.handle_all_urls", "delegate_permission/common.get_login_creds" },
                    target = new { @namespace = "android_app", package_name = _options.AppId, sha256_cert_fingerprints = fingerprints },
                },
            });
        }

        [HttpGet("/.well-known/apple-app-site-association")]
        public IActionResult AppleAppSiteAssociation()
        {
            if (string.IsNullOrWhiteSpace(_options.AppleTeamId))
            {
                return NotFound();
            }

            string appId = $"{_options.AppleTeamId.Trim()}.{_options.AppId}";

            // Links open in the app, except API calls and file downloads, which only make sense to
            // the page that asked for them.
            return new JsonResult(new
            {
                applinks = new
                {
                    details = new[]
                    {
                        new
                        {
                            appIDs = new[] { appId },
                            components = new object[]
                            {
                                new Dictionary<string, object> { ["/"] = "/api/*", ["exclude"] = true },
                                new Dictionary<string, object> { ["/"] = "/*" },
                            },
                        },
                    },
                },
                webcredentials = new { apps = new[] { appId } },
            })
            { ContentType = "application/json" };
        }
    }
}
