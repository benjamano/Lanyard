using System.Text.Json;
using Lanyard.API.Controllers;
using Lanyard.Application.Services.MobileApp;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.MobileApp;

// The files phones fetch to trust the Lanyard app: nothing is claimed until it's configured, and
// once it is, the app id and keys come out exactly as Android and Apple expect them.
[TestClass]
public class MobileAppLinksControllerTests
{
    private static MobileAppLinksController Controller(MobileAppOptions options) => new(Options.Create(options));

    private static string Json(object? value) => JsonSerializer.Serialize(value);

    [TestMethod]
    public void BothFiles_NotConfigured_AreNotFound()
    {
        MobileAppLinksController controller = Controller(new MobileAppOptions());

        Assert.IsInstanceOfType<NotFoundResult>(controller.AndroidAssetLinks());
        Assert.IsInstanceOfType<NotFoundResult>(controller.AppleAppSiteAssociation());
    }

    [TestMethod]
    public void AssetLinks_ListsThePackageAndFingerprints()
    {
        MobileAppLinksController controller = Controller(new MobileAppOptions { AndroidCertFingerprints = [" aa:bb:cc ", ""] });

        string json = Json(((OkObjectResult)controller.AndroidAssetLinks()).Value);

        StringAssert.Contains(json, "\"package_name\":\"uk.co.benjaminmercer.lanyard\"");
        StringAssert.Contains(json, "\"sha256_cert_fingerprints\":[\"AA:BB:CC\"]");
        StringAssert.Contains(json, "\"namespace\":\"android_app\"");
        StringAssert.Contains(json, "delegate_permission/common.get_login_creds");
    }

    [TestMethod]
    public void AppleFile_UsesTeamAndAppId_AndKeepsApiLinksInTheBrowser()
    {
        JsonResult result = (JsonResult)Controller(new MobileAppOptions { AppleTeamId = "ABCDE12345" }).AppleAppSiteAssociation();

        string json = Json(result.Value);
        Assert.AreEqual("application/json", result.ContentType);
        StringAssert.Contains(json, "\"appIDs\":[\"ABCDE12345.uk.co.benjaminmercer.lanyard\"]");
        StringAssert.Contains(json, "\"webcredentials\":{\"apps\":[\"ABCDE12345.uk.co.benjaminmercer.lanyard\"]}");
        StringAssert.Contains(json, "{\"/\":\"/api/*\",\"exclude\":true}");
    }
}
