using Lanyard.Application.Services.Clients;
using Lanyard.Application.Services.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Clients;

[TestClass]
public class KioskHealthOptionsTests
{
    [TestMethod]
    public void EverySetting_IsRead()
    {
        KioskHealthOptions options = Read(
            ("HeartbeatIntervalSeconds", "31"), ("MissedBeatsBeforeUnresponsive", "4"), ("OfflineAfterMinutes", "6"),
            ("MinFreeDiskGb", "5.5"), ("MinFreeDiskPercent", "11"), ("HighCpuPercent", "91.5"), ("HighMemoryPercent", "92"),
            ("AlertsEnabled", "false"), ("NeedsAttentionAfterMinutes", "12"));

        Assert.AreEqual(31, options.HeartbeatIntervalSeconds);
        Assert.AreEqual(4, options.MissedBeatsBeforeUnresponsive);
        Assert.AreEqual(6, options.OfflineAfterMinutes);
        Assert.AreEqual(5.5, options.MinFreeDiskGb);
        Assert.AreEqual(11, options.MinFreeDiskPercent);
        Assert.AreEqual(91.5, options.HighCpuPercent);
        Assert.AreEqual(92, options.HighMemoryPercent);
        Assert.IsFalse(options.AlertsEnabled);
        Assert.AreEqual(12, options.NeedsAttentionAfterMinutes);
        Assert.AreEqual(0, options.Mistyped.Count);
    }

    [TestMethod]
    public void MistypedSettings_KeepTheirDefaults_AndAreNamed()
    {
        KioskHealthOptions options = Read(("OfflineAfterMinutes", "5 minutes"), ("MinFreeDiskGb", "5GB"), ("HighCpuPercent", "NaN"), ("AlertsEnabled", "yes"));

        Assert.AreEqual(5, options.OfflineAfterMinutes);
        Assert.AreEqual(5, options.MinFreeDiskGb);
        Assert.AreEqual(90, options.HighCpuPercent);
        Assert.IsTrue(options.AlertsEnabled);
        CollectionAssert.AreEquivalent(
            new MistypedSetting[] { new("Kiosks:Health:OfflineAfterMinutes", "5"), new("Kiosks:Health:MinFreeDiskGb", "5"), new("Kiosks:Health:HighCpuPercent", "90"), new("Kiosks:Health:AlertsEnabled", "True") },
            options.Mistyped.ToArray());
    }

    private static KioskHealthOptions Read(params (string Name, string Value)[] settings)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(x => $"{KioskHealthOptions.SectionName}:{x.Name}", x => (string?)x.Value))
            .Build();

        KioskHealthOptions options = new();
        options.Read(configuration.GetSection(KioskHealthOptions.SectionName));

        return options;
    }
}
