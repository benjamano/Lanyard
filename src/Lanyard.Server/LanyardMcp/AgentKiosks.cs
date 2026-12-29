using Lanyard.Shared.Enum;
using Lanyard.Shared.Kiosk;
using System.Globalization;
using Lanyard.Application.Services;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using ModelContextProtocol;

namespace Lanyard.Mcp;

// Several of the services behind the kiosk, show and laser tools take any kiosk id. The pages only
// ever hand them one from their company's own list, so every id from an agent is looked up here first.
public class AgentKiosks(IClientService clients)
{
    public async Task<Client> RequireAsync(Guid kioskId) =>
        AgentCaller.Unwrap(await clients.GetClientFromIdAsync(kioskId)) ?? throw new McpException("There is no kiosk with that id.");

    /// <summary>Venue time, to the minute.</summary>
    public static string Local(DateTime utc) => RotaTime.ToVenueLocal(utc).ToString("yyyy-MM-dd HH:mm");

    public static string? Local(DateTime? utc) => utc is DateTime value ? Local(value) : null;

    public static string LocalToTheSecond(DateTime utc) => RotaTime.ToVenueLocal(utc).ToString("yyyy-MM-dd HH:mm:ss");

    public static DateTime MinuteUtc(string value, string parameter)
    {
        if (!DateTime.TryParseExact(value, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime local))
        {
            throw new McpException($"{parameter} must be a date and time like 2027-01-31 14:30.");
        }

        return RotaTime.ToUtc(DateOnly.FromDateTime(local), TimeOnly.FromDateTime(local));
    }

    public static DateTime EndOfMinuteUtc(string value) => MinuteUtc(value, "until").AddMinutes(1).AddTicks(-1);

    public static SelfTestParts SelfTestPartsOf(IEnumerable<string> names)
    {
        SelfTestParts parts = names.Aggregate(SelfTestParts.None, (all, x) => all | AgentCaller.ParseEnum<SelfTestParts>(x, "parts"));

        return SelfTestPicks.Clean(parts) == parts ? parts
            : throw new McpException("Beep needs Speakers, and Flash needs Lights.");
    }

    public static List<string>? Names(SelfTestParts? parts) =>
        parts is SelfTestParts some ? [.. Enum.GetValues<SelfTestParts>().Where(x => x != SelfTestParts.None && some.HasFlag(x)).Select(x => x.ToString())] : null;
}
