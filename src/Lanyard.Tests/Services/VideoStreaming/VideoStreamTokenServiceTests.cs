using System;
using Lanyard.Application.Services.VideoStreaming;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.VideoStreaming
{
    [TestClass]
    public class VideoStreamTokenServiceTests
    {
        [TestMethod]
        public void PublisherToken_ValidatesForIssuingClientOnly()
        {
            VideoStreamTokenService service = new();
            Guid clientId = Guid.NewGuid();

            string token = service.IssuePublisherToken(clientId);

            Assert.IsTrue(service.ValidatePublisherToken(clientId, token));
            Assert.IsFalse(service.ValidatePublisherToken(Guid.NewGuid(), token), "A token must not validate for a different client.");
        }

        [TestMethod]
        public void ViewerToken_ValidatesForIssuingClientOnly()
        {
            VideoStreamTokenService service = new();
            Guid clientId = Guid.NewGuid();

            string token = service.IssueViewerToken(clientId);

            Assert.IsTrue(service.ValidateViewerToken(clientId, token));
            Assert.IsFalse(service.ValidateViewerToken(Guid.NewGuid(), token));
        }

        [TestMethod]
        public void PublisherAndViewerTokens_AreNotInterchangeable()
        {
            VideoStreamTokenService service = new();
            Guid clientId = Guid.NewGuid();

            string publisherToken = service.IssuePublisherToken(clientId);
            string viewerToken = service.IssueViewerToken(clientId);

            Assert.IsFalse(service.ValidateViewerToken(clientId, publisherToken), "A publisher token must not authorise a viewer.");
            Assert.IsFalse(service.ValidatePublisherToken(clientId, viewerToken), "A viewer token must not authorise a publisher.");
        }

        [TestMethod]
        public void Validate_RejectsNullEmptyAndUnknownTokens()
        {
            VideoStreamTokenService service = new();
            Guid clientId = Guid.NewGuid();

            Assert.IsFalse(service.ValidatePublisherToken(clientId, null));
            Assert.IsFalse(service.ValidatePublisherToken(clientId, string.Empty));
            Assert.IsFalse(service.ValidatePublisherToken(clientId, "never-issued"));
            Assert.IsFalse(service.ValidateViewerToken(clientId, null));
            Assert.IsFalse(service.ValidateViewerToken(clientId, "never-issued"));
        }

        [TestMethod]
        public void IssuedTokens_AreUnique()
        {
            VideoStreamTokenService service = new();
            Guid clientId = Guid.NewGuid();

            string first = service.IssuePublisherToken(clientId);
            string second = service.IssuePublisherToken(clientId);

            Assert.AreNotEqual(first, second);
            Assert.IsTrue(service.ValidatePublisherToken(clientId, first), "Issuing a second token must not invalidate the first.");
            Assert.IsTrue(service.ValidatePublisherToken(clientId, second));
        }

        // A kiosk window keeps its token in its URL across a server restart; the new server must
        // take it back (same Data Protection keys), for that kiosk only.
        [TestMethod]
        public void ViewerToken_StillWorksAfterARestart_ForThatKioskOnly()
        {
            Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider keys = new();
            Lanyard.Tests.Services.Scheduling.TestClock clock = new(DateTime.UtcNow);
            Guid clientId = Guid.NewGuid();

            string token = new VideoStreamTokenService(keys, clock, null).IssueViewerToken(clientId);
            VideoStreamTokenService restarted = new(keys, clock, null);

            Assert.IsFalse(restarted.ValidateViewerToken(Guid.NewGuid(), token), "Another kiosk can't use it.");
            Assert.IsTrue(restarted.ValidateViewerToken(clientId, token));
            Assert.IsTrue(restarted.ValidateViewerToken(clientId, token), "And it slides as before.");
            Assert.IsFalse(restarted.ValidatePublisherToken(clientId, token));
            Assert.IsFalse(restarted.ValidateViewerToken(clientId, token[..^2] + "xx"), "A tampered token is refused.");
            Assert.IsFalse(new VideoStreamTokenService().ValidateViewerToken(clientId, token), "Other keys don't accept it.");
        }

        [TestMethod]
        public void ViewerToken_TooOldToComeBackAfterARestart()
        {
            Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider keys = new();
            Lanyard.Tests.Services.Scheduling.TestClock clock = new(DateTime.UtcNow);
            Guid clientId = Guid.NewGuid();

            string token = new VideoStreamTokenService(keys, clock, null).IssueViewerToken(clientId);
            clock.Advance(VideoStreamTokenService.MaxViewerTokenAge + TimeSpan.FromDays(1));

            Assert.IsFalse(new VideoStreamTokenService(keys, clock, null).ValidateViewerToken(clientId, token));
        }

        [TestMethod]
        public void ViewerToken_LeftIdlePastItsLifetime_DoesNotComeBack()
        {
            Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider keys = new();
            Lanyard.Tests.Services.Scheduling.TestClock clock = new(DateTime.UtcNow);
            VideoStreamTokenService service = new(keys, clock, null);
            Guid clientId = Guid.NewGuid();

            string token = service.IssueViewerToken(clientId);
            clock.Advance(VideoStreamTokenService.ViewerTokenLifetime + TimeSpan.FromHours(1));

            Assert.IsFalse(service.ValidateViewerToken(clientId, token), "Idle past its lifetime on the same server: lapsed, signed or not.");
            Assert.IsFalse(service.ValidateViewerToken(clientId, token));
        }

        [TestMethod]
        public void ViewerToken_UsedWithinADay_KeepsSliding()
        {
            Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider keys = new();
            Lanyard.Tests.Services.Scheduling.TestClock clock = new(DateTime.UtcNow);
            VideoStreamTokenService service = new(keys, clock, null);
            Guid clientId = Guid.NewGuid();

            string token = service.IssueViewerToken(clientId);

            // Idle 23 hours, used, idle another 23: still good, as each use buys another 24 hours.
            clock.Advance(TimeSpan.FromHours(23));
            Assert.IsTrue(service.ValidateViewerToken(clientId, token));
            clock.Advance(TimeSpan.FromHours(23));
            Assert.IsTrue(service.ValidateViewerToken(clientId, token));
        }

        [TestMethod]
        public void ViewerToken_UsedEveryDay_StopsAfterAMonth()
        {
            Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider keys = new();
            Lanyard.Tests.Services.Scheduling.TestClock clock = new(DateTime.UtcNow);
            VideoStreamTokenService service = new(keys, clock, null);
            Guid clientId = Guid.NewGuid();
            string token = service.IssueViewerToken(clientId);

            for (int day = 1; day <= 30; day++)
            {
                clock.Advance(TimeSpan.FromHours(23.9));
                Assert.IsTrue(service.ValidateViewerToken(clientId, token), $"Day {day}.");
            }

            clock.Advance(TimeSpan.FromHours(4));
            Assert.IsFalse(service.ValidateViewerToken(clientId, token));
        }
    }
}
