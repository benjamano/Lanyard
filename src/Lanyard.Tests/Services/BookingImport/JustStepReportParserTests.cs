using Lanyard.Application.Services.BookingImport;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.BookingImport;

[TestClass]
public class JustStepReportParserTests
{
    // Mirrors the shape of a Just Step Online "Report" table (day-header rows, twelve-cell booking
    // rows, a totals row and sub-tables) with invented data.
    private const string Fixture = """
        <table>
          <thead>
            <tr><th>Party Ref</th><th>Party Time</th><th>Contact</th><th>Tel No</th><th>Child Name</th><th>Party Type / Comments</th><th>No.Of children</th><th>Total Due</th><th>Discount</th><th>Paid</th><th>Balance Due</th><th>Book Type</th></tr>
          </thead>
          <tbody>
            <tr><td colspan="12">Friday   02-01-2026</td></tr>
            <tr>
              <td>8388</td><td>Play &amp; Inflatable Exclusive hire 6:30PM - 08:30PM</td><td>Alex Carter</td><td>07000000001</td>
              <td>Robin Carter,2023-01-06,</td><td>Play &amp; Inflatable Exclusive Hire</td><td>50</td><td>300.00</td><td>0.00</td><td>100.00</td><td>200.00</td><td>Confirmed</td>
            </tr>
            <tr>
              <td>8322</td><td>Adventure Play and Laser Party10:30AM - 12:30PM</td><td>Jordan Lee</td><td>07000000002</td>
              <td>Sam Lee,2016-01-02,Boy</td><td>Play and Laser Party</td><td>10</td><td>210.00</td><td>0.00</td><td>50.00</td><td>160.00</td><td>Confirmed</td>
            </tr>
            <tr><td colspan="5">Totals for Friday   02-01-2026</td><td>510</td><td>0.00</td><td>150</td><td>360</td><td></td></tr>
            <tr><td colspan="12">Saturday   03-01-2026</td></tr>
            <tr>
              <td>9107</td><td>Adventure Play Party 11:30am - 01:30pm</td><td>test not a party</td><td></td>
              <td></td><td>Party Info</td><td>10</td><td>180.00</td><td>0.00</td><td>0.00</td><td>180.00</td><td>Provisional</td>
            </tr>
            <tr>
              <td>8400</td><td>4.30pm to 6.30pm</td><td>Chris Moss</td><td>07000000003</td>
              <td>Pat Moss,1970-01-01,Boy</td><td>Adventure Play Party</td><td>12</td><td>216.00</td><td>0.00</td><td>50.00</td><td>166.00</td><td>Confirmed</td>
            </tr>
            <tr><td colspan="5">Totals for Saturday   03-01-2026</td><td>22</td><td>0.00</td><td>50</td><td>346</td><td></td></tr>
          </tbody>
        </table>
        """;

    [TestMethod]
    public void Parse_ReadsEveryBookingRowAndSkipsHeadersAndTotals()
    {
        IReadOnlyList<ExternalBookingDto> bookings = JustStepReportParser.Parse(Fixture)!;

        Assert.AreEqual(4, bookings.Count);
        CollectionAssert.AreEquivalent(new[] { "8388", "8322", "9107", "8400" }, bookings.Select(b => b.Ref).ToArray());
    }

    [TestMethod]
    public void Parse_AttachesTheDayHeaderDateToEachBooking()
    {
        IReadOnlyList<ExternalBookingDto> bookings = JustStepReportParser.Parse(Fixture)!;

        Assert.AreEqual(new DateOnly(2026, 1, 2), bookings.Single(b => b.Ref == "8388").PartyDate);
        Assert.AreEqual(new DateOnly(2026, 1, 3), bookings.Single(b => b.Ref == "9107").PartyDate);
    }

    [TestMethod]
    public void Parse_ReadsStartAndEndTimesAcrossFormats()
    {
        IReadOnlyList<ExternalBookingDto> bookings = JustStepReportParser.Parse(Fixture)!;

        ExternalBookingDto evening = bookings.Single(b => b.Ref == "8388");
        Assert.AreEqual(new TimeOnly(18, 30), evening.StartTime);
        Assert.AreEqual(new TimeOnly(20, 30), evening.EndTime);

        // No space before the time, AM/PM once.
        ExternalBookingDto morning = bookings.Single(b => b.Ref == "8322");
        Assert.AreEqual(new TimeOnly(10, 30), morning.StartTime);
        Assert.AreEqual(new TimeOnly(12, 30), morning.EndTime);

        // "4.30pm to 6.30pm": dot separator, shared meridiem, "to" instead of "-".
        ExternalBookingDto dotted = bookings.Single(b => b.Ref == "8400");
        Assert.AreEqual(new TimeOnly(16, 30), dotted.StartTime);
        Assert.AreEqual(new TimeOnly(18, 30), dotted.EndTime);
    }

    [TestMethod]
    public void Parse_ReadsChildNameAndDob_TreatingPlaceholderAsMissing()
    {
        IReadOnlyList<ExternalBookingDto> bookings = JustStepReportParser.Parse(Fixture)!;

        ExternalBookingDto withDob = bookings.Single(b => b.Ref == "8322");
        Assert.AreEqual("Sam Lee", withDob.ChildName);
        Assert.AreEqual(new DateOnly(2016, 1, 2), withDob.ChildDob);

        // 1970-01-01 is Just Step's "not entered" placeholder.
        ExternalBookingDto placeholder = bookings.Single(b => b.Ref == "8400");
        Assert.IsNull(placeholder.ChildDob);
    }

    [TestMethod]
    public void Parse_ReadsMoneyQuantityAndProvisionalFlag()
    {
        IReadOnlyList<ExternalBookingDto> bookings = JustStepReportParser.Parse(Fixture)!;

        ExternalBookingDto confirmed = bookings.Single(b => b.Ref == "8388");
        Assert.AreEqual(50, confirmed.Quantity);
        Assert.AreEqual(300.00m, confirmed.TotalDue);
        Assert.AreEqual(100.00m, confirmed.Paid);
        Assert.AreEqual(200.00m, confirmed.Balance);
        Assert.IsFalse(confirmed.IsProvisional);

        Assert.IsTrue(bookings.Single(b => b.Ref == "9107").IsProvisional);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("<html><body><p>No report here</p></body></html>")]
    [DataRow("<table><tr><td>No party table</td></tr></table>")]
    public void Parse_NoPartyTable_ReturnsNull(string html)
    {
        Assert.IsNull(JustStepReportParser.Parse(html));
    }

    // Just Step lists party food after a day's totals, as a table inside the row for that party.
    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    public void Parse_PartyFoodInsideARow_IsNotTakenForABooking(int foodLines)
    {
        string lines = string.Concat(Enumerable.Repeat("<tr><td>Hot food</td><td>5</td><td></td><td></td></tr>", foodLines));
        string food = $"""
            <tr><td>Party Ref</td><td>Party Time</td><td>Extras</td></tr>
            <tr><td>8322</td><td>Adventure Play Party 10:30AM - 12:30PM</td><td><table>
              <tr><td>Title</td><td>Qty</td><td>Options</td><td>Requests</td></tr>{lines}
            </table></td></tr>
            <tr><td colspan="12">Saturday   03-01-2026</td></tr>
            """;
        string html = Fixture.Replace("""<tr><td colspan="12">Saturday   03-01-2026</td></tr>""", food);
        Assert.AreNotEqual(Fixture, html);

        IReadOnlyList<ExternalBookingDto>? bookings = JustStepReportParser.Parse(html);

        Assert.IsNotNull(bookings);
        CollectionAssert.AreEqual(new[] { "8388", "8322", "9107", "8400" }, bookings.Select(b => b.Ref).ToArray());
        Assert.AreEqual("Sam Lee", bookings[1].ChildName);
    }

    private static ExternalBookingDto WithExtras(params string[] lines)
    {
        string food = $"""
            <tr><td>Party Ref</td><td>Party Time</td><td>Extras</td></tr>
            <tr><td>8322</td><td>Adventure Play Party 10:30AM - 12:30PM</td><td><table>
              <tr><td>Title</td><td>Qty</td><td>Options</td><td>Requests</td></tr>{string.Concat(lines)}
            </table></td></tr>
            <tr><td colspan="12">Saturday   03-01-2026</td></tr>
            """;
        IReadOnlyList<ExternalBookingDto> bookings = JustStepReportParser.Parse(Fixture.Replace("""<tr><td colspan="12">Saturday   03-01-2026</td></tr>""", food))!;
        Assert.IsTrue(bookings.Where(x => x.Ref != "8322").All(x => x.Food is null && x.Request is null), "Another party got them.");

        return bookings.Single(x => x.Ref == "8322");
    }

    private static string Extra(string title, string options = "", string request = "", int qty = 1) =>
        $"<tr><td>{title}</td><td>{qty}</td><td>{options}</td><td>{request}</td></tr>";

    [TestMethod]
    [DataRow("Choose Food Type", "Hot Food~!", 1, ImportedPartyFood.Hot)]
    [DataRow("Choose Food Type", "Hot Food", 1, ImportedPartyFood.Hot)]
    [DataRow("Choose Food Type", "Cold Food~!", 1, ImportedPartyFood.Cold)]
    [DataRow("Choose Food Type", "Hot Food~!Cold Food~!", 1, ImportedPartyFood.Both)]
    [DataRow("Hot food", "", 5, ImportedPartyFood.Hot)]
    [DataRow("Cold lunch box", "", 9, ImportedPartyFood.Cold)]
    [DataRow("Hot &amp; Cold Food", "", 1, ImportedPartyFood.Both)]
    [DataRow("Choose Food Type", "Hot and cold food", 1, ImportedPartyFood.Both)]
    [DataRow("Choose hot or cold food", "Hot Food~!", 1, ImportedPartyFood.Hot)]
    [DataRow("Choose hot or cold food", "", 1, null)]
    [DataRow("Hot food", "", 0, null)]
    [DataRow("Balloons", "Red", 2, null)]
    public void Parse_ReadsTheFoodOrdered(string title, string options, int qty, ImportedPartyFood? expected)
    {
        Assert.AreEqual(expected, WithExtras(Extra(title, options, qty: qty)).Food);
    }

    [TestMethod]
    public void Parse_FoodOnSeparateLines_IsBoth()
    {
        Assert.AreEqual(ImportedPartyFood.Both, WithExtras(Extra("Hot food"), Extra("Cold lunch box")).Food);
    }

    [TestMethod]
    public void Parse_ReadsWhatTheCustomerTyped_AsPlainText()
    {
        Assert.IsNull(WithExtras(Extra("Hot food")).Request);
        Assert.AreEqual("No nuts please\nNear the door", WithExtras(Extra("Hot food", request: " No <b>nuts</b>\n please"), Extra("Cold lunch box", request: "Near the door"), Extra("Hot food", request: "Near the door")).Request);

        // Something that looks like the report's own headings or totals is still just text.
        ExternalBookingDto odd = WithExtras(Extra("Hot food", request: "Totals for Friday 02-01-2026"));
        Assert.AreEqual("Totals for Friday 02-01-2026", odd.Request);
    }

    [TestMethod]
    public void Parse_LongRequest_IsCutWithoutBreakingAnEmoji()
    {
        Assert.AreEqual(PartyBookingRequest.MaxLength, WithExtras(Extra("Hot food", request: new string('x', 5000))).Request!.Length);

        string emoji = WithExtras(Extra("Hot food", request: new string('x', PartyBookingRequest.MaxLength - 1) + "\U0001F382 and more")).Request!;
        Assert.AreEqual(PartyBookingRequest.MaxLength - 1, emoji.Length);
    }

    [TestMethod]
    public void ParseEmails_ReadsTheEmailForEachRef()
    {
        IReadOnlyDictionary<string, string> emails = JustStepReportParser.ParseEmails("""
            <table>
              <tr><th>Party Ref</th><th>Party Time</th><th>Contact</th><th>Tel No / Email</th><th>Party Type</th></tr>
              <tr><td>Friday 02-01-2026</td></tr>
              <tr><td>8388</td><td>02-01-2026</td><td>Alex Carter</td><td>07700900001 / alex@example.com</td><td>Play</td></tr>
              <tr><td>8322</td><td>02-01-2026</td><td>Jordan Lee</td><td>07700900002 / </td><td>Play</td></tr>
              <tr><td>Totals</td><td>2</td></tr>
            </table>
            """);

        Assert.AreEqual(1, emails.Count);
        Assert.AreEqual("alex@example.com", emails["8388"]);
        Assert.AreEqual(0, JustStepReportParser.ParseEmails(Fixture).Count, "The other report has no emails.");
    }

    [TestMethod]
    public void ParseBookedDates_ReadsWhenEachRefWasBooked()
    {
        IReadOnlyDictionary<string, DateTime>? booked = JustStepReportParser.ParseBookedDates("""
            <table>
              <tr><th>Party Ref</th><th>Contact</th><th>Booked Date</th><th>Party Type</th></tr>
              <tr><td>8388</td><td>Alex Carter</td><td>2026-07-04 21:15:30</td><td>Play</td></tr>
              <tr><td>8322</td><td>Jordan Lee</td><td>0000-00-00 00:00:00</td><td>Play</td></tr>
              <tr><td>Totals</td><td>2</td></tr>
            </table>
            """);

        Assert.AreEqual(1, booked!.Count);
        Assert.AreEqual(new DateTime(2026, 7, 4, 21, 15, 30), booked["8388"]);
        Assert.IsNull(JustStepReportParser.ParseBookedDates(Fixture), "The other report doesn't say.");
    }

    [TestMethod]
    [DataRow("04-07-2026 21:15", false)]
    [DataRow("", true)]
    [DataRow("0000-00-00 00:00:00", true)]
    public void ParseBookedDates_WrittenAnotherWay_IsntTheSameAsNotKnown(string cell, bool understood)
    {
        IReadOnlyDictionary<string, DateTime>? booked = JustStepReportParser.ParseBookedDates(
            $"<table><tr><th>Party Ref</th><th>Booked Date</th></tr><tr><td>8388</td><td>{cell}</td></tr></table>");

        Assert.AreEqual(understood, booked is not null);
    }

    [TestMethod]
    public void Parse_ColumnsSwappedAround_ReturnsNull()
    {
        string swapped = Fixture.Replace("<th>Contact</th><th>Tel No</th>", "<th>Tel No</th><th>Contact</th>");

        Assert.IsNull(JustStepReportParser.Parse(swapped));
    }

    [TestMethod]
    public void Parse_HeadingsDifferOnlyInCaseSpacingOrPunctuation_StillReads()
    {
        string restyled = Fixture.Replace("No.Of children", "NO. OF CHILDREN").Replace("Party Ref", " party  ref ");

        Assert.AreEqual(4, JustStepReportParser.Parse(restyled)!.Count);
    }

    [TestMethod]
    public void Parse_ExtraColumnAtTheEnd_StillReads()
    {
        string extra = Fixture.Replace("<th>Book Type</th>", "<th>Book Type</th><th>Channel</th>");

        Assert.AreEqual(4, JustStepReportParser.Parse(extra)!.Count);
    }

    // Read against the day before, or skipped, these bookings would be moved or cancelled.
    [TestMethod]
    [DataRow("Friday   02-01-2026")]
    [DataRow("Saturday   03-01-2026")]
    public void Parse_DayHeadingInANewFormat_ReturnsNull(string heading)
    {
        string changed = Fixture.Replace($"<td colspan=\"12\">{heading}</td>", "<td colspan=\"12\">2 January 2026</td>");

        Assert.IsNull(JustStepReportParser.Parse(changed));
    }

    // One unreadable booking among good ones would be cancelled if it were skipped.
    [TestMethod]
    public void Parse_OneReferenceInANewFormat_ReturnsNull()
    {
        Assert.IsNull(JustStepReportParser.Parse(Fixture.Replace("<td>8322</td>", "<td>#8322</td>")));
    }

    [TestMethod]
    public void Parse_DayWithNoBookingWeCanRead_ReturnsNull()
    {
        string shorter = Fixture.Replace("<td>200.00</td><td>Confirmed</td>", "<td>200.00</td>").Replace("<td>160.00</td><td>Confirmed</td>", "<td>160.00</td>");

        Assert.IsNull(JustStepReportParser.Parse(shorter));
    }

    [TestMethod]
    [DataRow("Totals for Friday")]
    [DataRow("Totals for Saturday")]
    public void Parse_DayWithoutItsTotals_ReturnsNull(string totals)
    {
        Assert.IsNull(JustStepReportParser.Parse(Fixture.Replace(totals, "Other")));
    }

    [TestMethod]
    public void Parse_ReportThatStopsPartway_ReturnsNull()
    {
        Assert.IsNull(JustStepReportParser.Parse(Fixture[..Fixture.IndexOf("<td>8400</td>", StringComparison.Ordinal)]));
    }

    [TestMethod]
    public void Parse_OtherTotalsInsideADay_StillReads()
    {
        string subtotal = Fixture.Replace("<td colspan=\"12\">Friday   02-01-2026</td></tr>",
            "<td colspan=\"12\">Friday   02-01-2026</td></tr><tr><td>Totals for extras</td><td>5.00</td></tr>");

        Assert.AreEqual(4, JustStepReportParser.Parse(subtotal)!.Count);
    }

    [TestMethod]
    public void Parse_PartyTableWithNoBookings_ReturnsNone()
    {
        string none = Fixture[..Fixture.IndexOf("<tbody>", StringComparison.Ordinal)] + "</table>";

        Assert.AreEqual(0, JustStepReportParser.Parse(none)!.Count);
    }
}
