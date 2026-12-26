using System.ComponentModel;
using System.Text;
using Lanyard.Application.Services.Dmx;
using Lanyard.Application.Services.Dmx.Ofl;
using Lanyard.Infrastructure.DTO.Dmx;
using Lanyard.Infrastructure.Models.Dmx;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record FixtureChannel(int Channel, string Label, string Role, bool Fine);

public record FixtureInfo(
    Guid Id, string Name, int StartChannel, int ChannelCount, Guid ModeId, string? Type, string? Mode, List<FixtureChannel> Channels,
    [property: Description("Other fixtures that use some of the same channels.")] List<string> Overlaps);

public record FixtureModeInfo(Guid ModeId, string Name, int ChannelCount);

public record FixtureTypeInfo(Guid TypeId, string Source, string Manufacturer, string Model, List<FixtureModeInfo> Modes);

public record LibraryMode(string Name, int ChannelCount, bool Supported, string? WhyNot, List<string>? Channels);

public record LibraryFixture(string Key, string Manufacturer, string Model, List<LibraryMode> Modes);

public record LibraryResults(string Source, List<LibraryFixture> Fixtures);

public record NewColourRange([property: Description("0 to 255")] int From, [property: Description("0 to 255")] int To, [property: Description("Like #ff0000.")] string Colour);

public record NewFixtureChannel(
    string Label,
    [property: Description("What it does: Generic, NoFunction, Intensity, Red, Green, Blue, White, WarmWhite, ColdWhite, Amber, Lime, Uv, Indigo, Cyan, Magenta, Yellow, "
        + "ColorTemperature, ColorWheel, ColorMacro, Strobe, Pan, Tilt, PanTiltSpeed, Gobo, Prism, Focus, Zoom, Iris, Frost, Speed, Effect, Fog or Maintenance.")] string Role,
    [property: Description("A fine channel that follows the coarse one before it.")] bool Fine = false,
    [property: Description("For ColorWheel, ColorMacro and Strobe: which values show which colour.")] NewColourRange[]? ColourRanges = null);

public record NewFixtureMode(string Name, NewFixtureChannel[] Channels);

// Fixtures and fixture types, from the desk's Manage fixtures dialog.
[McpServerToolType]
[Authorize(Roles = "Admin, CanManageDmxSystems")]
public class LightingFixtureTools(IDmxFixtureService fixtures, IDmxFixtureDefinitionService definitions, IOflCatalogueService library, AgentKiosks kiosks)
{
    private const int MaxLibraryResults = 20;

    [McpServerTool(Name = "lanyard_lighting_fixtures", Title = "List lights", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The fixtures on a kiosk and what each of their channels does.")]
    public async Task<List<FixtureInfo>> ListAsync(Guid kioskId)
    {
        await kiosks.RequireAsync(kioskId);
        List<DmxFixture> all = [.. AgentCaller.Unwrap(await fixtures.GetFixturesForClientAsync(kioskId)).OrderBy(x => x.StartChannel)];

        return [.. all.Select(x => Describe(x, all.Where(o => o.Id != x.Id && o.StartChannel < x.StartChannel + Count(x) && x.StartChannel < o.StartChannel + Count(o)).Select(o => o.Name)))];
    }

    [McpServerTool(Name = "lanyard_lighting_fixtures_save", Title = "Add or change a light", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds a fixture to a kiosk, or changes one. Only what you pass is changed. The start channel must match the one set on the light itself.")]
    public async Task<FixtureInfo> SaveAsync(
        Guid kioskId,
        [Description("Leave out to add one.")] Guid? fixtureId = null,
        string? name = null,
        [Description("1 to 512")] int? startChannel = null,
        [Description("From lanyard_lighting_fixture_types.")] Guid? modeId = null,
        [Description("Allow it to share channels with another fixture, so they do the same thing.")] bool allowOverlap = false)
    {
        // Adding one doesn't check whose kiosk it is.
        await kiosks.RequireAsync(kioskId);

        DmxFixture? existing = fixtureId is Guid id
            ? AgentCaller.Unwrap(await fixtures.GetFixturesForClientAsync(kioskId)).FirstOrDefault(x => x.Id == id) ?? throw new McpException("That light isn't on this kiosk.")
            : null;

        string label = name ?? existing?.Name ?? throw new McpException("Give the light a name.");
        int start = startChannel ?? existing?.StartChannel ?? throw new McpException("Say which channel it starts at.");
        Guid mode = modeId ?? existing?.FixtureModeId ?? throw new McpException("Say what kind of light it is. See lanyard_lighting_fixture_types.");
        Guid saved;

        if (existing is null)
        {
            saved = AgentCaller.Unwrap(await fixtures.CreateFixtureAsync(kioskId, label, start, mode, allowOverlap)).Id;
        }
        else
        {
            AgentCaller.Unwrap(await fixtures.UpdateFixtureAsync(existing.Id, label, start, mode, allowOverlap));
            saved = existing.Id;
        }

        DmxFixture now = AgentCaller.Unwrap(await fixtures.GetFixturesForClientAsync(kioskId)).First(x => x.Id == saved);

        return Describe(now, AgentCaller.Unwrap(await fixtures.GetOverlapsAsync(kioskId, now.StartChannel, Count(now), now.Id)).Select(x => x.FixtureName));
    }

    [McpServerTool(Name = "lanyard_lighting_fixtures_delete", Title = "Remove a light", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Removes a fixture from a kiosk. Scenes keep the levels they have for its channels. This can't be undone.")]
    public async Task<RemovedItem> DeleteAsync(Guid fixtureId)
    {
        AgentCaller.Unwrap(await fixtures.DeleteFixtureAsync(fixtureId));

        return new RemovedItem(fixtureId, "Removed.");
    }

    [McpServerTool(Name = "lanyard_lighting_fixture_types", Title = "List kinds of light", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The kinds of light you can add: the built-in ones and your company's own. For others, search lanyard_lighting_library.")]
    public async Task<List<FixtureTypeInfo>> TypesAsync() => [.. AgentCaller.Unwrap(await definitions.GetDefinitionsAsync()).Select(Describe)];

    [McpServerTool(Name = "lanyard_lighting_library", Title = "Search the light library", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Searches the Open Fixture Library by make and model, up to 20 results, or gives every channel of one fixture by its key.")]
    public LibraryResults Library(string? search = null, [Description("A key from a search.")] string? key = null)
    {
        OflSnapshotInfo info = AgentCaller.Unwrap(library.GetSnapshotInfo());
        string source = $"Open Fixture Library, {info.FixtureCount} fixtures";

        if (key is not null)
        {
            OflParsedFixture found = AgentCaller.Unwrap(library.GetFixture(key));

            return new LibraryResults(source, [new LibraryFixture(found.Key, found.Manufacturer, found.Model,
                [.. found.Modes.Select(x => new LibraryMode(x.Name, x.ChannelCount, x.IsSupported, x.UnsupportedReason, [.. x.Channels.OrderBy(c => c.Offset).Select(c => c.Label)]))])]);
        }

        if (string.IsNullOrWhiteSpace(search))
        {
            throw new McpException("Pass a make or model to search for, or a key.");
        }

        return new LibraryResults(source, [.. AgentCaller.Unwrap(library.Search(search, MaxLibraryResults)).Select(x => new LibraryFixture(x.Key, x.Manufacturer, x.Model,
            [.. x.Modes.Select(m => new LibraryMode(m.Name, m.ChannelCount, m.IsSupported, null, null))]))]);
    }

    [McpServerTool(Name = "lanyard_lighting_fixture_types_add", Title = "Add a kind of light", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds a kind of light for your company, one of three ways: libraryKey from lanyard_lighting_library; oflJson, the text of an Open Fixture Library file; or modes, describing it yourself.")]
    public async Task<FixtureTypeInfo> AddTypeAsync(
        string? libraryKey = null,
        string? oflJson = null,
        [Description("Needed with oflJson and with modes.")] string? manufacturer = null,
        [Description("Needed with modes.")] string? model = null,
        NewFixtureMode[]? modes = null,
        CancellationToken cancellationToken = default)
    {
        if (new object?[] { libraryKey, oflJson, modes }.Count(x => x is not null) != 1)
        {
            throw new McpException("Pass one of libraryKey, oflJson or modes.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (libraryKey is not null)
        {
            return Describe(AgentCaller.Unwrap(await definitions.ImportFromLibraryAsync(libraryKey)));
        }

        if (string.IsNullOrWhiteSpace(manufacturer))
        {
            throw new McpException("Say who makes it.");
        }

        if (oflJson is not null)
        {
            byte[] file = Encoding.UTF8.GetBytes(oflJson);

            if (file.Length > OflFixtureParser.MaxFileBytes)
            {
                throw new McpException("That file is too big to be a fixture.");
            }

            using MemoryStream stream = new(file);

            return Describe(AgentCaller.Unwrap(await definitions.ImportFromFileAsync(stream, manufacturer)));
        }

        return Describe(AgentCaller.Unwrap(await definitions.CreateCustomAsync(new CustomFixtureInput(
            manufacturer, model ?? throw new McpException("Say which model it is."),
            [.. modes!.Select(x => new CustomFixtureModeInput(x.Name, [.. (x.Channels ?? []).Select(c => new CustomFixtureChannelInput(
                c.Label, AgentCaller.ParseEnum<DmxChannelRole>(c.Role, "role"), c.Fine,
                [.. (c.ColourRanges ?? []).Select(r => new CustomFixtureColorRangeInput(Level(r.From), Level(r.To), r.Colour))]))]))]))));
    }

    [McpServerTool(Name = "lanyard_lighting_fixture_types_delete", Title = "Remove a kind of light", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Removes one of your company's own kinds of light. The built-in ones can't be removed.")]
    public async Task<RemovedItem> DeleteTypeAsync(Guid typeId)
    {
        AgentCaller.Unwrap(await definitions.DeleteDefinitionAsync(typeId));

        return new RemovedItem(typeId, "Removed.");
    }

    private static byte Level(int value) => value is >= 0 and <= 255 ? (byte)value : throw new McpException("Colour ranges go from 0 to 255.");

    private static int Count(DmxFixture x) => x.FixtureMode?.ChannelCount ?? 1;

    private static FixtureInfo Describe(DmxFixture x, IEnumerable<string> overlaps) => new(
        x.Id, x.Name, x.StartChannel, Count(x), x.FixtureModeId,
        x.FixtureMode?.Definition is DmxFixtureDefinition type ? $"{type.Manufacturer} {type.Model}".Trim() : null, x.FixtureMode?.Name,
        [.. (x.FixtureMode?.Channels ?? []).OrderBy(c => c.Offset).Select(c => new FixtureChannel(x.StartChannel + c.Offset, c.Label, c.Role.ToString(), c.FineLevel > 0))],
        [.. overlaps]);

    private static FixtureTypeInfo Describe(DmxFixtureDefinition x) => new(
        x.Id, x.Source.ToString(), x.Manufacturer, x.Model, [.. x.Modes.OrderBy(m => m.SortOrder).Select(m => new FixtureModeInfo(m.Id, m.Name, m.ChannelCount))]);
}
