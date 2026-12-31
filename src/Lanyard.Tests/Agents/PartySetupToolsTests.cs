using Lanyard.Application.Services;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Models;
using Lanyard.Mcp;
using Lanyard.Mcp.Tools;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol;
using Moq;

namespace Lanyard.Tests.Agents;

// What lanyard_parties_set_room says when only one of its two steps works.
[TestClass]
public class PartySetupToolsTests
{
    private static readonly LocationScope Scope = new(false, 3, 7, "Venue", IsManager: true);
    private readonly PartyBooking _party = new() { Id = Guid.NewGuid(), CompanyId = 7, LocationId = 3, ChildName = "Robin", Room = "Jungle", ExpectedChildren = 52 };
    private readonly Mock<IPartyRoomService> _rooms = new();
    private readonly Mock<IPartyBookingService> _parties = new();

    private PartySetupTools Tools()
    {
        Mock<ICurrentUserAccessor> user = new();
        user.Setup(x => x.GetCurrentUserIdAsync()).ReturnsAsync(Result<string>.Ok("manager"));
        Mock<ICurrentLocationContext> location = new();
        location.Setup(x => x.GetScopeAsync()).ReturnsAsync(Result<LocationScope>.Ok(Scope));
        AgentCaller caller = new(user.Object, location.Object, Mock.Of<ICompanyLocationService>());

        return new PartySetupTools(_rooms.Object, Mock.Of<IPartySettingsService>(), Mock.Of<IPartyStaffingService>(), _parties.Object, Mock.Of<IPartyDocumentService>(),
            caller, new AgentLookups(Mock.Of<IServiceProvider>(), caller));
    }

    [TestMethod]
    public async Task SetRoom_SavedButItsSizeCantBeRead_IsntReportedAsAFailure()
    {
        _parties.Setup(x => x.SetRoomAsync(Scope, _party.Id, "Jungle", "manager")).ReturnsAsync(Result<PartyBooking>.Ok(_party));
        _rooms.Setup(x => x.GetRoomsAsync(Scope, 3)).ReturnsAsync(Result<List<PartyRoom>>.Fail("Database busy"));

        PartySetupDone done = await Tools().SetRoomAsync(_party.Id, "Jungle");

        StringAssert.Contains(done.Message, "is in Jungle");
        StringAssert.Contains(done.Message, "couldn't be checked");
    }

    [TestMethod]
    public async Task SetRoom_NotSaved_IsStillAFailure()
    {
        _parties.Setup(x => x.SetRoomAsync(Scope, _party.Id, "Jungle", "manager")).ReturnsAsync(Result<PartyBooking>.Fail("Party not found."));

        McpException refused = await Assert.ThrowsExactlyAsync<McpException>(() => Tools().SetRoomAsync(_party.Id, "Jungle"));

        StringAssert.Contains(refused.Message, "Party not found.");
    }
}
