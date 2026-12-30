using System.Text;
using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Parties;

[TestClass]
public class PartyCertificateTests
{
    private static readonly PartyCertificate Hawk = new("Top score!", "Hawk", 4480);

    private static PartyCertificateModel Model(params PartyCertificate[] certificates) => new(certificates, new DateOnly(2027, 1, 16), null, "#167a47", "Play2Day");

    [TestMethod]
    public void EveryBoxACertificateCanHave_PrintsSomething_AndNoneCanBeAName()
    {
        IReadOnlyList<PartyTemplateFieldKind> kinds = PartyTemplateFields.AllowedKinds(PartyArtworkDocument.LaserCertificate);

        CollectionAssert.AreEqual(new[] { "Top score!", "Hawk", "4,480 points", "16 January 2027" },
            kinds.Select(x => PartyDocumentRenderer.CertificateValue(x, Model(Hawk), Hawk)).ToArray());
        Assert.AreEqual("1 point", PartyDocumentRenderer.CertificateValue(PartyTemplateFieldKind.Score, Model(Hawk), Hawk with { Score = 1 }));

        foreach (PartyTemplateFieldKind other in System.Enum.GetValues<PartyTemplateFieldKind>().Except(kinds))
        {
            Assert.AreEqual(string.Empty, PartyDocumentRenderer.CertificateValue(other, Model(Hawk), Hawk), $"{other} isn't for a certificate.");
        }
    }

    // A long gun name or a wide tie would only show up as a layout exception.
    [TestMethod]
    public void Render_CopesWithLongNamesAndATieOfFive_WithAndWithoutArtwork()
    {
        PartyCertificate longName = new("Top score on the red team!", new string('W', 60), int.MaxValue);
        PartyDocumentTemplate template = PartyTemplateFields.Default(PartyArtworkDocument.LaserCertificate, 1);
        byte[] picture = Convert.FromBase64String(Lanyard.Application.Services.Common.QrCodeDataUri.Create("artwork", 4).Split(',')[1]);
        PartyCertificateModel plain = Model(longName, Hawk, Hawk, Hawk, Hawk);

        foreach (PartyCertificateModel model in new[] { plain, plain with { Artwork = new PartyArtwork(template, PartyTemplateFields.Parse(template.FieldsJson), picture) } })
        {
            byte[] pdf = PartyDocumentRenderer.RenderCertificates(model);
            Assert.AreEqual("%PDF", Encoding.ASCII.GetString(pdf, 0, 4));
        }
    }

    [TestMethod]
    [DataRow("Laser + Play", null, false, "laser, lazer", true, PartyLaserUse.Automatic)]
    [DataRow("Lazer + Play", null, false, "laser, lazer", false, PartyLaserUse.Suggested)]
    [DataRow("Soft play", null, false, "laser, lazer", true, PartyLaserUse.None)]
    [DataRow("Soft play", null, false, null, true, PartyLaserUse.Suggested)]
    [DataRow("Exclusive hire", null, true, "laser", true, PartyLaserUse.Automatic)]
    [DataRow("Laser tag only", PrivateHireKind.LaserTagOnly, true, null, true, PartyLaserUse.Automatic)]
    [DataRow("Laser tag + Play", PrivateHireKind.LaserTagAndPlay, true, "laser", false, PartyLaserUse.Suggested)]
    [DataRow("Play only", PrivateHireKind.PlayOnly, false, null, true, PartyLaserUse.None)]
    [DataRow("Play only", PrivateHireKind.PlayOnly, true, null, true, PartyLaserUse.Suggested)]
    public void Use_SaysWhatTheSettingsDoWithEachType(string name, PrivateHireKind? hire, bool hasArena, string? words, bool automatic, PartyLaserUse expected) =>
        Assert.AreEqual(expected, PartyLaserRules.Use(new PartyLaserType(name, hire, hasArena), words, automatic));
}
