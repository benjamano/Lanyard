using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.LaserGuns;

/// <summary>What counts as wrong or unsaved on the gun names card.</summary>
[TestClass]
public class GunNameSheetTests
{
    private static readonly GunNameSheet Saved = new() { LocationId = 1, Guns = [new(1, "Alpha"), new(2, "Cobra"), new(3, "")] };

    private static string Problems(params GunNameRow[] guns) =>
        string.Join("; ", GunNameRules.Problems(guns).OrderBy(x => x.Key).Select(x => $"{x.Key}: {x.Value}"));

    [TestMethod]
    public void ADuplicate_IsMarkedOnBothGuns_WhateverTheCapitalsOrSpaces()
    {
        Assert.AreEqual("2: Same name as gun 11; 11: Same name as gun 2", Problems(new(2, "Cobra"), new(5, "Hawk"), new(11, " cobra ")));
    }

    [TestMethod]
    public void AnotherGunsNumber_CantBeAName_ButItsOwnCan()
    {
        Assert.AreEqual("4: Same name as gun 7", Problems(new(4, "gun 7"), new(5, "Gun 5"), new(7, ""), new(8, "Gunner")));
    }

    [TestMethod]
    public void BlankNames_AreFine_AndTwelveCharactersIsTheMost()
    {
        Assert.AreEqual("4: Enter 12 characters or fewer", Problems(new(1, ""), new(2, "  "), new(3, "Twelve chars"), new(4, "Thirteen char")));
    }

    [TestMethod]
    public void AnAddedGunWithNoName_IsNothingToSave()
    {
        Assert.AreEqual(Saved, Saved.With(4, " "));
        Assert.AreNotEqual(Saved, Saved.With(4, "Hawk"));
    }

    [TestMethod]
    public void ReadingAgain_KeepsWhatWasTyped_AndTakesOtherPeoplesChanges()
    {
        GunNameSheet read = Saved.With(1, "Apollo").With(9, "Ghost");

        GunNameSheet merged = Saved.With(3, "Hawk").With(4, "").Over(Saved, read);

        Assert.AreEqual("1:Apollo, 2:Cobra, 3:Hawk, 4:, 9:Ghost", string.Join(", ", merged.Guns.Select(x => $"{x.Number}:{x.Name}")));
    }

    [TestMethod]
    public void ReadingAgain_DoesntPutBackANameSomeoneElseCleared()
    {
        GunNameSheet read = Saved with { Guns = [new(1, "Alpha")] };

        Assert.AreEqual(read, Saved.Over(Saved, read));
    }

    [TestMethod]
    public void ReadingAgain_AfterTheKioskMoved_ShowsTheNewLocationsGuns()
    {
        GunNameSheet read = new() { LocationId = 2, Guns = [new(1, "Ghost")] };

        Assert.AreEqual(read, Saved.With(3, "Hawk").Over(Saved, read));
    }
}
