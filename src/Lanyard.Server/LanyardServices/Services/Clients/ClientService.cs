using Lanyard.Application.Services.Clients;
using Lanyard.Application.SignalR;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.DTO.Dmx;
using Lanyard.Infrastructure.DTO.VideoDevices;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Infrastructure.Models.Dmx;
using Lanyard.Shared.Audio;
using Lanyard.Shared.Contracts;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.SignalR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;

namespace Lanyard.Application.Services;

public class ClientService(IDbContextFactory<ApplicationDbContext> factory,
    IHubContext<SignalRControlHub> hubContext,
    ILogger<ClientService> logger,
    IMemoryCache cache,
    IKioskFleetEventBus fleetEvents,
    IClientEqualiserEventBus equaliserEvents,
    IHallOfFameCache hallOfFameCache) : IClientService
{
    private readonly IDbContextFactory<ApplicationDbContext> _factory = factory;
    private readonly IHubContext<SignalRControlHub> _hubContext = hubContext;
    private readonly ILogger<ClientService> _logger = logger;
    private readonly IMemoryCache _cache = cache;
    private readonly IKioskFleetEventBus _fleetEvents = fleetEvents;
    private readonly IClientEqualiserEventBus _equaliserEvents = equaliserEvents;
    private readonly IHallOfFameCache _hallOfFameCache = hallOfFameCache;

    public async Task<Result<Client?>> GetClientFromIdAsync(Guid clientId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            Client? client = await ctx.Clients
                .TagWith("Client by id")
                .TagWithCallSite()
                .Where(x => x.Id == clientId)
                .FirstOrDefaultAsync();

            return Result<Client?>.Ok(client);

        }
        catch (Exception ex)
        {
            _logger.LogError("Error getting client from ID: {Message}", ex.Message);
            return Result<Client?>.Fail(ex.Message);
        }
    }

    public async Task<Result<string?>> GetClientCurrentConnectionIdAsync(Guid clientId)
    {
        try
        {
            if (_cache.TryGetValue(clientId, out string? cachedConnectionId))
            {
                return Result<string?>.Ok(cachedConnectionId);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            string? connectionId = await ctx.Clients
                .AsNoTracking()
                .TagWith("Most recent SignalR connection id of a kiosk")
                .TagWithCallSite()
                .Where(x => x.Id == clientId)
                .Select(x => x.MostRecentConnectionId)
                .FirstOrDefaultAsync();

            if (connectionId != null)
            {
                _cache.Set(clientId, connectionId, TimeSpan.FromMinutes(10));
            }
            else
            {
                // Cache the miss too, briefly. A DMX scene looping for a kiosk that has never
                // connected otherwise hits the database on every step; the connect path
                // overwrites this entry with the real connection id as soon as one exists.
                _cache.Set(clientId, (string?)null, TimeSpan.FromSeconds(10));
            }

            return Result<string?>.Ok(connectionId);
        }
        catch (Exception ex)
        {
            _logger.LogError("Error getting client connection ID: {Message}", ex.Message);
            return Result<string?>.Fail(ex.Message);
        }
    }

    public async Task<Result<bool>> IsClientConnectedAsync(Guid clientId)
    {
        try
        {
            // An existence check for one client, not a load of every connected client row.
            // Automation action executors call this per action.
            List<string> ids = GetConnectedConnectionIds().ToList();

            if (ids.Count == 0)
            {
                return Result<bool>.Ok(false);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            bool isConnected = await ctx.Clients
                .AsNoTracking()
                .TagWith("Whether the kiosk is on one of the live connections")
                .TagWithCallSite()
                .AnyAsync(x => x.Id == clientId && ids.Contains(x.MostRecentConnectionId ?? ""));

            return Result<bool>.Ok(isConnected);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error checking whether client {ClientId} is connected", clientId);
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task<Result<Client?>> CreateClientAsync(Client newClient)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            ctx.Clients.Add(newClient);

            await ctx.SaveChangesAsync();

            _fleetEvents.Publish(newClient.CompanyId);

            return Result<Client?>.Ok(newClient);
        }
        catch (Exception ex)
        {
            return Result<Client?>.Fail(ex.Message);
        }
    }

    public async Task<Result<Client?>> UpdateClientAsync(Client updatedClient)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            ctx.Clients.Update(updatedClient);

            // Callers here write back a whole Client they loaded earlier (the settings tabs, the
            // hub on every connect), so a stale copy would quietly undo an admin's update setting.
            // Those two columns are owned by ClientUpdatePolicyService.SetUpdateRingAsync alone.
            EntityEntry<Client> entry = ctx.Entry(updatedClient);
            entry.Property(x => x.UpdateRing).IsModified = false;
            entry.Property(x => x.PinnedClientVersion).IsModified = false;

            // Same for the offline fallback settings, owned by UpdateOfflineFallbackSettingsAsync.
            entry.Property(x => x.OfflineFallbackEnabled).IsModified = false;
            entry.Property(x => x.OfflineAfterSeconds).IsModified = false;
            entry.Property(x => x.ProjectionCacheLimitMb).IsModified = false;

            // And the location, owned by SetClientLocationAsync, and the music schedule override,
            // owned by MusicScheduleEngine.
            entry.Property(x => x.LocationId).IsModified = false;
            entry.Property(x => x.MusicScheduleOverrideUntilUtc).IsModified = false;

            // And the party room, owned by SetClientPartyRoomAsync.
            entry.Property(x => x.PartyRoom).IsModified = false;

            // And who may sign in on its screens, which a page holding an older copy must not undo.
            entry.Property(x => x.SignInEnabled).IsModified = false;
            entry.Property(x => x.SignInWithPin).IsModified = false;
            entry.Property(x => x.SignInWithQr).IsModified = false;
            entry.Property(x => x.SignInIdleMinutes).IsModified = false;

            // And the nightly self-test, owned by KioskSelfTestService: undoing when it last ran would
            // run it again.
            entry.Property(x => x.NightlyTestEnabled).IsModified = false;
            entry.Property(x => x.NightlyTestAfterRestart).IsModified = false;
            entry.Property(x => x.NightlyTestTime).IsModified = false;
            entry.Property(x => x.NightlyTestParts).IsModified = false;
            entry.Property(x => x.NightlyTestHandledUtc).IsModified = false;

            // Except that a changed restart moves a test that follows it. The next one, not one that
            // would have been due earlier today.
            if (await NightlyTestMovesAsync(ctx, updatedClient))
            {
                updatedClient.NightlyTestHandledUtc = DateTime.UtcNow;
                entry.Property(x => x.NightlyTestHandledUtc).IsModified = true;
            }

            // And the equaliser, owned by SetClientEqualiserAsync: the Music page changes it live
            // while a settings dialog may be holding an older copy of the client.
            entry.Property(x => x.EqBassDb).IsModified = false;
            entry.Property(x => x.EqMidDb).IsModified = false;
            entry.Property(x => x.EqTrebleDb).IsModified = false;

            await ctx.SaveChangesAsync();

            // Keep both cached connection-ID lookups in sync immediately, otherwise a
            // client that reconnects with a new connection ID keeps routing commands to
            // the dead old one (GetClientCurrentConnectionIdAsync/GetClientIdFromConnectionIdAsync)
            // for up to their 10-minute TTL.
            _cache.Set(updatedClient.Id, updatedClient.MostRecentConnectionId, TimeSpan.FromMinutes(10));

            if (!string.IsNullOrEmpty(updatedClient.MostRecentConnectionId))
            {
                _cache.Set(updatedClient.MostRecentConnectionId, updatedClient.Id, TimeSpan.FromMinutes(10));
            }

            _fleetEvents.Publish(updatedClient.CompanyId);

            return Result<Client?>.Ok(updatedClient);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error updating client {ClientId}", updatedClient.Id);
            return Result<Client?>.Fail(ex.Message);
        }
    }

    private static async Task<bool> NightlyTestMovesAsync(ApplicationDbContext ctx, Client client) =>
        await ctx.Clients
            .AsNoTracking()
            .TagWith("Whether a kiosk's scheduled restart is being changed and its nightly self-test follows it")
            .TagWithCallSite()
            .AnyAsync(x => x.Id == client.Id && x.NightlyTestEnabled && x.NightlyTestAfterRestart && (x.AutoRestartEnabled != client.AutoRestartEnabled || x.AutoRestartIntervalUnit != client.AutoRestartIntervalUnit
                || x.AutoRestartIntervalCount != client.AutoRestartIntervalCount || x.AutoRestartTimeOfDay != client.AutoRestartTimeOfDay));

    public async Task<Result<bool>> RecordDisconnectAsync(Guid clientId, string connectionId, DateTime disconnectedAtUtc)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            // One conditional UPDATE, so the check and the write can't be split by a reconnect.
            if (ctx.Database.IsRelational())
            {
                int updated = await ctx.Clients
                    .TagWith("Record the disconnect time of a kiosk, only if still on that connection")
                    .TagWithCallSite()
                    .Where(x => x.Id == clientId && x.MostRecentConnectionId == connectionId)
                    .ExecuteUpdateAsync(x => x.SetProperty(c => c.LastDisconnectDate, disconnectedAtUtc));

                return Result<bool>.Ok(updated > 0);
            }

            // EF InMemory (tests) has no ExecuteUpdate. A tracked change still only writes the
            // one column.
            Client? client = await ctx.Clients
                .TagWith("Client by id, to record its disconnect time when bulk update is unavailable")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == clientId);

            if (client == null || client.MostRecentConnectionId != connectionId)
            {
                return Result<bool>.Ok(false);
            }

            client.LastDisconnectDate = disconnectedAtUtc;
            await ctx.SaveChangesAsync();

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error recording the disconnect of client {ClientId}", clientId);
            return Result<bool>.Fail(ex.Message);
        }
    }

    // For writes that only hold the client's id: the Clients page and the shared client list need
    // the company to refresh.
    private async Task PublishFleetChangeAsync(ApplicationDbContext ctx, Guid clientId)
    {
        int? companyId = await ctx.Clients
            .AsNoTracking()
            .TagWith("Company of the kiosk, to publish a fleet change")
            .TagWithCallSite()
            .Where(x => x.Id == clientId)
            .Select(x => (int?)x.CompanyId)
            .FirstOrDefaultAsync();

        if (companyId is int id)
        {
            _fleetEvents.Publish(id);
        }
    }

    // Wraps the process-static hub connection set behind an overridable member so tests can
    // substitute it, mirroring IsClientConnected on the automation action executors. The set
    // is private static readonly on the hub with no InternalsVisibleTo, so there is no other
    // way to exercise IsCurrentlyConnected.
    protected internal virtual IReadOnlyCollection<string> GetConnectedConnectionIds()
    {
        return SignalRControlHub.ConnectedIds;
    }

    public async Task<Result<IEnumerable<Client>>> GetConnectedClientsAsync()
    {
        try
        {
            List<string> ids = GetConnectedConnectionIds().ToList();

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            IEnumerable<Client> clients = await ctx.Clients
                .TagWith("Kiosks currently on a live connection")
                .TagWithCallSite()
                .Where(x => ids.Contains(x.MostRecentConnectionId ?? ""))
                .ToListAsync();

            return Result<IEnumerable<Client>>.Ok(clients);
        }
        catch (Exception ex)
        {
            return Result<IEnumerable<Client>>.Fail(ex.Message);
        }
    }

    public async Task<Result<IEnumerable<ClientConnectedDTO>>> GetClientsAsync()
    {
        try
        {
            List<string> ids = GetConnectedConnectionIds().ToList();

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            IEnumerable<ClientConnectedDTO> clients = await ctx.Clients
                .AsNoTracking()
                .TagWith("Kiosk list with connection status, for the clients page")
                .TagWithCallSite()
                .Select(x => new ClientConnectedDTO
                {
                    Id = x.Id,
                    Name = x.Name,
                    Notes = x.Notes,
                    MostRecentIpAddress = x.MostRecentIpAddress,
                    MostRecentConnectionId = x.MostRecentConnectionId,
                    LastLogin = x.LastLogin,
                    LastUpdateDate = x.LastUpdateDate,
                    LastDisconnectDate = x.LastDisconnectDate,
                    CreateDate = x.CreateDate,
                    ReportedClientVersion = x.ReportedClientVersion,
                    ClientVersionReportedAt = x.ClientVersionReportedAt,
                    IsCurrentlyConnected = ids.Contains(x.MostRecentConnectionId ?? "")
                })
                .ToListAsync();

            return Result<IEnumerable<ClientConnectedDTO>>.Ok(clients);
        }
        catch (Exception ex)
        {
            return Result<IEnumerable<ClientConnectedDTO>>.Fail(ex.Message);
        }
    }

    public async Task<Result<IEnumerable<ClientConnectedWithCapabilitiesDTO>>> GetClientsWithCapabilitiesAsync()
    {
        try
        {
            List<string> ids = GetConnectedConnectionIds().ToList();

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            IEnumerable<ClientConnectedWithCapabilitiesDTO> clients = await ctx.Clients
                .AsNoTracking()
                .TagWith("Kiosk list with connection status and capabilities")
                .TagWithCallSite()
                .Select(x => new ClientConnectedWithCapabilitiesDTO
                {
                    Id = x.Id,
                    Name = x.Name,
                    Notes = x.Notes,
                    MostRecentIpAddress = x.MostRecentIpAddress,
                    MostRecentConnectionId = x.MostRecentConnectionId,
                    LastLogin = x.LastLogin,
                    LastUpdateDate = x.LastUpdateDate,
                    LastDisconnectDate = x.LastDisconnectDate,
                    CreateDate = x.CreateDate,
                    ReportedClientVersion = x.ReportedClientVersion,
                    ClientVersionReportedAt = x.ClientVersionReportedAt,
                    LastAuthMethod = x.LastAuthMethod,
                    CompanyId = x.CompanyId,
                    UpdateRing = x.UpdateRing,
                    PinnedClientVersion = x.PinnedClientVersion,
                    IsCurrentlyConnected = ids.Contains(x.MostRecentConnectionId ?? ""),
                    ProjectionEnabled = ctx.ClientProjectionSettings
                        .AsNoTracking()
                        .Where(y => y.IsActive && x.Id == y.ClientId)
                        .Any(),
                    DmxEnabled = ctx.ClientAvailableDmxDevices
                        .AsNoTracking()
                        .Where(y => y.IsActive && x.Id == y.ClientId)
                        .Any(),
                    VideoDeviceCount = ctx.ClientAvailableVideoDevices
                        .AsNoTracking()
                        .Count(y => y.IsActive && x.Id == y.ClientId),
                    ZoneScoreboardVersion = ctx.ZoneScoreboardSettings
                        .AsNoTracking()
                        .Where(y => y.IsActive && x.Id == y.ClientId)
                        .Select(y => y.ZoneScoreboardVersion)
                        .FirstOrDefault()
                })
                .ToListAsync();

            return Result<IEnumerable<ClientConnectedWithCapabilitiesDTO>>.Ok(clients);
        }
        catch (Exception ex)
        {
            return Result<IEnumerable<ClientConnectedWithCapabilitiesDTO>>.Fail(ex.Message);
        }
    }

    public async Task<Result<IEnumerable<ClientProjectionSettings>>> GetClientProjectionSettingsAsync(Guid clientId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            IEnumerable<ClientProjectionSettings> projectionSettings = await ctx.ClientProjectionSettings
                .AsNoTracking()
                .TagWith("Active projection settings of a kiosk with schedule slots and program steps")
                .TagWithCallSite()
                .Where(x => x.ClientId == clientId)
                .Where(x => x.IsActive)
                .Include(x => x.Client)
                .Include(x => x.ScheduleSlots.Where(s => s.IsActive))
                .Include(x => x.ProjectionProgram)
                    // Soft-deleted steps must not reach kiosks, or a removed step keeps playing.
                    .ThenInclude(x => x!.ProjectionProgramSteps.Where(s => s.IsActive))
                        .ThenInclude(x => x.ParameterValues)
                            .ThenInclude(x => x.Parameter)
                .ToListAsync();

            return Result<IEnumerable<ClientProjectionSettings>>.Ok(projectionSettings);
        }
        catch (Exception ex)
        {
            return Result<IEnumerable<ClientProjectionSettings>>.Fail(ex.Message);
        }
    }

    public async Task<Result<IEnumerable<ClientProjectionSettings>>> GetClientProjectionSettingsForSendingToClientAsync(Guid clientId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            IEnumerable<ClientProjectionSettings> projectionSettings = await ctx.ClientProjectionSettings
                .AsNoTracking()
                .TagWith("Active projection settings of a kiosk with their programs, to send to it")
                .TagWithCallSite()
                .Where(x => x.ClientId == clientId)
                .Where(x => x.IsActive)
                .Include(x => x.Client)
                .Include(x => x.ProjectionProgram)
                .ToListAsync();

            return Result<IEnumerable<ClientProjectionSettings>>.Ok(projectionSettings);
        }
        catch (Exception ex)
        {
            return Result<IEnumerable<ClientProjectionSettings>>.Fail(ex.Message);
        }
    }

    public async Task<Result<Guid>> GetClientIdFromConnectionIdAsync(string connectionId)
    {
        if (_cache.TryGetValue(connectionId, out Guid cachedClientId))
        {
            return Result<Guid>.Ok(cachedClientId);
        }

        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            Client? client = await ctx.Clients
                .AsNoTracking()
                .TagWith("Kiosk currently on this connection id")
                .TagWithCallSite()
                .Where(x => x.MostRecentConnectionId == connectionId)
                .FirstOrDefaultAsync();

            if (client == null)
            {
                return Result<Guid>.Fail("Client not found for the given connection ID.");
            }

            _cache.Set(connectionId, client.Id, TimeSpan.FromMinutes(10));

            return Result<Guid>.Ok(client.Id);
        }
        catch (Exception ex)
        {
            return Result<Guid>.Fail(ex.Message);
        }
    }

    public async Task<Result<bool>> SetClientAvailableScreensAsync(Guid ClientId, IEnumerable<ClientAvailableScreenDTO> screens)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            Client? client = await ctx.Clients
                .AsNoTracking()
                .TagWith("Check the kiosk exists before replacing its available screens")
                .TagWithCallSite()
                .Where(x => x.Id == ClientId)
                .FirstOrDefaultAsync();

            if (client == null)
            {
                return Result<bool>.Fail("Client not found for the given client ID.");
            }

            IEnumerable<ClientAvailableScreen> existingScreens = screens
                .Select(x => new ClientAvailableScreen
                {
                    ClientId = ClientId,
                    Name = x.Name,
                    Index = x.Index,
                    Width = x.Width,
                    Height = x.Height,
                    IsActive = true
                });

            IEnumerable<ClientAvailableScreen> screensFound = await ctx.ClientAvailableScreens
                .TagWith("Screens recorded for the kiosk, tracked to sync with the reported ones")
                .TagWithCallSite()
                .Where(x => x.ClientId == ClientId)
                .ToListAsync();

            foreach (ClientAvailableScreen screenFound in screensFound)
            {
                if (!existingScreens.Any(s => s.Name.Equals(screenFound.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    screenFound.IsActive = false;
                }
            }

            foreach (ClientAvailableScreen incoming in existingScreens)
            {
                ClientAvailableScreen? match = screensFound.Where(x => x.Name.Equals(incoming.Name, StringComparison.OrdinalIgnoreCase)).FirstOrDefault();

                if (match == null)
                {
                    incoming.ClientId = ClientId;
                    incoming.IsActive = true;

                    ctx.ClientAvailableScreens.Add(incoming);
                }
                else
                {
                    match.IsActive = true;
                    match.Width = incoming.Width;
                    match.Height = incoming.Height;
                    match.Index = incoming.Index;
                }
            }

            await ctx.SaveChangesAsync();

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task<Result<IEnumerable<ClientAvailableScreen>>> GetClientAvailableScreensAsync(Guid clientId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            IEnumerable<ClientAvailableScreen> screens = await ctx.ClientAvailableScreens
                .AsNoTracking()
                .TagWith("Active screens of a kiosk in index order")
                .TagWithCallSite()
                .Where(x => x.ClientId == clientId)
                .Where(x => x.IsActive)
                .OrderBy(x => x.Index)
                .ToListAsync();

            return Result<IEnumerable<ClientAvailableScreen>>.Ok(screens);
        }
        catch (Exception ex)
        {
            return Result<IEnumerable<ClientAvailableScreen>>.Fail(ex.Message);
        }
    }

    public async Task<Result<Guid>> AddClientProjectionAsync(ClientProjectionSettings clientProjectionSettings)
    {
        try
        {
            if (clientProjectionSettings.ProjectionProgramId == Guid.Empty)
            {
                return Result<Guid>.Fail("Projection program ID is required.");
            }

            if (clientProjectionSettings.ClientId == Guid.Empty)
            {
                return Result<Guid>.Fail("Client ID is required.");
            }

            if (clientProjectionSettings.DisplayIndex < 0)
            {
                return Result<Guid>.Fail("Display index must be zero or greater.");
            }

            if (clientProjectionSettings.Height == null || clientProjectionSettings.Height <= 0)
            {
                return Result<Guid>.Fail("Height must be greater than zero.");
            }

            if (clientProjectionSettings.Width == null || clientProjectionSettings.Width <= 0)
            {
                return Result<Guid>.Fail("Width must be greater than zero.");
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            clientProjectionSettings.Client = null;
            clientProjectionSettings.ProjectionProgram = null;

            clientProjectionSettings.IsActive = true;

            // Changing a screen's show removes its row and adds another. Sign-in belongs to the screen,
            // so it carries over: a screen that hid everything mustn't start showing it.
            ClientProjectionSettings? before = await ctx.ClientProjectionSettings
                .AsNoTracking()
                .TagWith("Earlier rows of a kiosk screen being given a show, to keep its sign-in setting")
                .TagWithCallSite()
                .Where(x => x.ClientId == clientProjectionSettings.ClientId && x.DisplayIndex == clientProjectionSettings.DisplayIndex)
                .OrderByDescending(x => x.SignInMode != KioskSignInMode.Off)
                .FirstOrDefaultAsync();

            if (before is not null)
            {
                clientProjectionSettings.SignInMode = before.SignInMode;
                clientProjectionSettings.HasInput = before.HasInput;
            }

            ctx.Add(clientProjectionSettings);

            await ctx.SaveChangesAsync();

            await PublishFleetChangeAsync(ctx, clientProjectionSettings.ClientId);

            await SendUpdatedProjectionProgramInfoToClientsAsync(clientProjectionSettings.ProjectionProgramId);

            return Result<Guid>.Ok(clientProjectionSettings.Id);
        }
        catch (Exception ex)
        {
            return Result<Guid>.Fail(ex.Message);
        }
    }

    public async Task<Result<bool>> DeleteClientProjectionSettingsAsync(Guid clientProjectionSettingsId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            ClientProjectionSettings? projectionSettings = await ctx.ClientProjectionSettings
                .TagWith("Projection setting by id, tracked so it can be deleted")
                .TagWithCallSite()
                .Where(x => x.Id == clientProjectionSettingsId)
                .FirstOrDefaultAsync();

            if (projectionSettings == null)
            {
                return Result<bool>.Fail("Client projection settings not found.");
            }

            projectionSettings.IsActive = false;

            await ctx.SaveChangesAsync();

            await PublishFleetChangeAsync(ctx, projectionSettings.ClientId);

            await SendUpdatedProjectionProgramInfoToClientsAsync(projectionSettings.ProjectionProgramId);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail(ex.Message);
        }
    }

    public Result<IEnumerable<ClientProjectionSettingsDTO>> ConvertIntoClientProjectionSettingsDTO(IEnumerable<ClientProjectionSettings> settings)
    {
        try
        {
            IList<ClientProjectionSettingsDTO> dtoList = [];

            foreach (ClientProjectionSettings setting in settings)
            {
                // A deleted program's assignment row can outlive it; don't send it to the kiosk.
                if (setting.ProjectionProgram == null || !setting.ProjectionProgram.IsActive)
                {
                    continue;
                }

                if (setting.Width == null || setting.Height == null)
                {
                    continue;
                }

                List<ProjectionProgramStepDTO> steps = [];

                foreach (ProjectionProgramStep step in setting.ProjectionProgram.ProjectionProgramSteps.OrderBy(x => x.SortOrder))
                {
                    List<ProjectionProgramParameterValueDTO> parameterValues = [];

                    foreach (ProjectionProgramParameterValue paramValue in step.ParameterValues)
                    {
                        ProjectionProgramStepTemplateParameterDTO param = new()
                        {
                            Name = paramValue.Parameter!.Name,
                            Description = paramValue.Parameter.Description,
                            DataType = paramValue.Parameter.DataType,
                            IsRequired = paramValue.Parameter.IsRequired
                        };

                        ProjectionProgramParameterValueDTO paramDto = new()
                        {
                            Parameter = param,
                            Value = paramValue.Value
                        };

                        parameterValues.Add(paramDto);
                    }

                    ProjectionProgramStepDTO stepDto = new()
                    {
                        SortOrder = step.SortOrder,
                        ParameterValues = parameterValues
                    };

                    steps.Add(stepDto);
                }

                ProjectionProgramDTO projectionProgram = new()
                {
                    Id = setting.ProjectionProgramId,

                    Name = setting.ProjectionProgram.Name,
                    Description = setting.ProjectionProgram.Description,

                    ProjectionProgramSteps = steps
                };

                ClientProjectionSettingsDTO dto = new()
                {
                    DisplayIndex = setting.DisplayIndex,

                    Height = setting.Height ?? 0,
                    Width = setting.Width ?? 0,

                    IsBorderless = setting.IsBorderless,
                    IsFullScreen = setting.IsFullScreen,

                    KeepWhenOffline = setting.SignInMode != KioskSignInMode.Off && setting.Client?.SignInEnabled == true,

                    ProjectionProgram = projectionProgram,
                };

                dtoList.Add(dto);
            }

            return Result<IEnumerable<ClientProjectionSettingsDTO>>.Ok(dtoList);
        }
        catch (Exception ex)
        {
            return Result<IEnumerable<ClientProjectionSettingsDTO>>.Fail(ex.Message);
        }
    }

    // Re-sends a kiosk its ambient programs. The kiosk leaves windows already showing the same
    // program alone, so this doesn't restart anything; it also prompts the kiosk to refetch its
    // offline manifest.
    private async Task SendProjectionProgramsToClientAsync(Client client)
    {
        if (string.IsNullOrEmpty(client.MostRecentConnectionId))
        {
            return;
        }

        Result<IEnumerable<ClientProjectionSettings>> result = await GetClientProjectionSettingsAsync(client.Id);

        if (!result.IsSuccess)
        {
            return;
        }

        Result<IEnumerable<ClientProjectionSettingsDTO>> resultDto = ConvertIntoClientProjectionSettingsDTO(result.Data!);

        if (!resultDto.IsSuccess || resultDto.Data == null)
        {
            return;
        }

        await _hubContext.Clients.Client(client.MostRecentConnectionId).SendAsync("ReceiveProjectionPrograms", resultDto.Data);
    }

    public async Task<Result<bool>> UpdateOfflineFallbackSettingsAsync(Guid clientId, bool enabled, int offlineAfterSeconds, int cacheLimitMb)
    {
        if (offlineAfterSeconds < KioskOfflineLimits.MinOfflineAfterSeconds || offlineAfterSeconds > KioskOfflineLimits.MaxOfflineAfterSeconds)
        {
            return Result<bool>.Fail($"Switch to offline after must be between {KioskOfflineLimits.MinOfflineAfterSeconds} and {KioskOfflineLimits.MaxOfflineAfterSeconds} seconds.");
        }

        if (cacheLimitMb < KioskOfflineLimits.MinCacheLimitMb)
        {
            return Result<bool>.Fail($"Cache limit must be at least {KioskOfflineLimits.MinCacheLimitMb} MB.");
        }

        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            Client? client = await ctx.Clients
                .TagWith("Client by id, tracked to update its offline fallback settings")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == clientId);

            if (client == null)
            {
                return Result<bool>.Fail("Client not found.");
            }

            client.OfflineFallbackEnabled = enabled;
            client.OfflineAfterSeconds = offlineAfterSeconds;
            client.ProjectionCacheLimitMb = cacheLimitMb;

            await ctx.SaveChangesAsync();

            _logger.LogInformation("Updated offline fallback for client {ClientId}: enabled {Enabled}, after {OfflineAfterSeconds}s, cache {CacheLimitMb}MB", clientId, enabled, offlineAfterSeconds, cacheLimitMb);

            await SendProjectionProgramsToClientAsync(client);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error updating offline fallback settings for client {ClientId}", clientId);
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task<Result<bool>> SetClientLocationAsync(Guid clientId, int? locationId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            Client? client = await ctx.Clients
                .TagWith("Client by id, tracked to change its location")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == clientId);

            if (client == null)
            {
                return Result<bool>.Fail("Client not found.");
            }

            // Locations have no tenant filter, so the company has to be checked here.
            if (locationId is int id)
            {
                bool isOwnLocation = await ctx.Locations
                    .AsNoTracking()
                    .TagWith("Whether the location is an active one in the kiosk's company")
                    .TagWithCallSite()
                    .AnyAsync(x => x.Id == id && x.CompanyId == client.CompanyId && x.IsActive);

                if (!isOwnLocation)
                {
                    return Result<bool>.Fail("That location isn't one of this company's active locations.");
                }
            }

            client.LocationId = locationId;

            await ctx.SaveChangesAsync();

            // Its scores, old ones included, take the names of the guns where it is now.
            _hallOfFameCache.Invalidate(client.CompanyId);

            _logger.LogInformation("Set location of client {ClientId} to {LocationId}", clientId, locationId);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error setting the location of client {ClientId}", clientId);
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task<Result<bool>> SetClientPartyRoomAsync(Guid clientId, string? partyRoom)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            Client? client = await ctx.Clients
                .TagWith("Client by id, tracked to change its party room")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == clientId);

            if (client == null)
            {
                return Result<bool>.Fail("Client not found.");
            }

            string? room = Lanyard.Application.Services.Parties.PartyRooms.Normalise(partyRoom);

            if (partyRoom is not null && partyRoom.Trim().Length > Lanyard.Application.Services.Parties.PartyRooms.MaxLength)
            {
                return Result<bool>.Fail("The party room can be at most 100 characters.");
            }

            client.PartyRoom = room;

            await ctx.SaveChangesAsync();

            _logger.LogInformation("Set party room of client {ClientId} to {PartyRoom}", clientId, room);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error setting the party room of client {ClientId}", clientId);
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task<Result<bool>> SetClientSignInAsync(Guid clientId, KioskSignInChoices options)
    {
        if (!KioskSignInScreen.IdleChoices.Contains(options.IdleMinutes))
        {
            return Result<bool>.Fail($"Choose {string.Join(", ", KioskSignInScreen.IdleChoices)} minutes.");
        }

        if (options is { Enabled: true, WithPin: false, WithQr: false })
        {
            return Result<bool>.Fail("Choose Name and PIN, QR code or both.");
        }

        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            Client? client = await ctx.Clients
                .TagWith("Client by id, tracked to change its sign-in settings")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == clientId);

            if (client == null)
            {
                return Result<bool>.Fail("Client not found.");
            }

            client.SignInEnabled = options.Enabled;
            client.SignInWithPin = options.WithPin;
            client.SignInWithQr = options.WithQr;
            client.SignInIdleMinutes = options.IdleMinutes;

            // Removed rows too: AddClientProjectionAsync carries on from them.
            List<ClientProjectionSettings> rows = await ctx.ClientProjectionSettings
                .TagWith("A kiosk's screens, tracked to change what they show before sign-in")
                .TagWithCallSite()
                .Where(x => x.ClientId == clientId)
                .ToListAsync();

            foreach (KioskScreenSignIn screen in options.Screens)
            {
                foreach (ClientProjectionSettings row in rows.Where(x => x.DisplayIndex == screen.DisplayIndex))
                {
                    row.SignInMode = screen.Mode;
                    row.HasInput = screen.HasInput;
                }
            }

            await ctx.SaveChangesAsync();

            _logger.LogInformation("Set sign-in of client {ClientId}: enabled {Enabled}, PIN {WithPin}, QR code {WithQr}, {IdleMinutes} minutes without use",
                clientId, options.Enabled, options.WithPin, options.WithQr, options.IdleMinutes);

            // The kiosk app keeps the windows of these screens open when it loses the server.
            await SendProjectionProgramsToClientAsync(client);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error setting sign-in of client {ClientId}", clientId);
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task<Result<bool>> TriggerProjectionProgramOnClientAsync(Guid clientId, Guid projectionProgramId, int? displayIndex = null)
    {
        try
        {
            Result<Client?> getResult = await GetClientFromIdAsync(clientId);

            if (!getResult.IsSuccess || getResult.Data == null)
            {
                return Result<bool>.Fail("Failed to get client.");
            }

            string? connectionId = getResult.Data.MostRecentConnectionId;

            if (string.IsNullOrEmpty(connectionId))
            {
                return Result<bool>.Fail("Client has no active connection.");
            }

            // It would open a window of its own over the screen: signed out if nobody can see it, and
            // signing out whoever is using it if somebody is.
            if (getResult.Data.SignInEnabled)
            {
                await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

                if (await KioskSignInRows.OnScreenAsync(ctx, clientId, displayIndex ?? 0))
                {
                    return Result<bool>.Fail("Staff sign in on that screen, so a show can't be played on it.");
                }
            }

            await using (ApplicationDbContext ctx = await _factory.CreateDbContextAsync())
            {
                // The page would only say the show isn't set up there.
                if (await KioskSignInRows.OnlyBehindSignInAsync(ctx, clientId, displayIndex ?? 0, projectionProgramId, isTemporary: true))
                {
                    return Result<bool>.Fail("That show is on a screen staff sign in on, so it can't be played on another one.");
                }
            }

            await _hubContext.Clients.Client(connectionId).SendAsync("TriggerProjectionProgram", projectionProgramId, displayIndex);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail(ex.Message);
        }
    }

    /// <summary>
    /// Tells a kiosk client to close the temporary projection window it opened on a display.
    /// Sent when the server-side runner finishes a triggered program's configured repeats:
    /// closing the window is what makes the client report ProjectionProgramCompleted, which
    /// restores that client's ambient projection settings.
    /// </summary>
    public Task<Result<bool>> CloseTemporaryProjectionWindowOnClientAsync(Guid clientId, int displayIndex) =>
        CloseWindowAsync(clientId, displayIndex, behindSignIn: false);

    public Task<Result<bool>> CloseTemporaryWindowBehindSignInAsync(Guid clientId, int displayIndex) =>
        CloseWindowAsync(clientId, displayIndex, behindSignIn: true);

    private async Task<Result<bool>> CloseWindowAsync(Guid clientId, int displayIndex, bool behindSignIn)
    {
        try
        {
            Result<Client?> getResult = await GetClientFromIdAsync(clientId);

            if (!getResult.IsSuccess || getResult.Data == null)
            {
                return Result<bool>.Fail("Failed to get client.");
            }

            string? connectionId = getResult.Data.MostRecentConnectionId;

            if (string.IsNullOrEmpty(connectionId))
            {
                return Result<bool>.Fail("Client has no active connection.");
            }

            // The kiosk closes whatever is open there. On a screen staff sign in on that is the sign-in
            // page itself, which would sign its person out and leave the Windows desktop.
            if (getResult.Data.SignInEnabled && !behindSignIn)
            {
                await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

                if (await KioskSignInRows.OnScreenAsync(ctx, clientId, displayIndex))
                {
                    return Result<bool>.Fail("Staff sign in on that screen, so it stays open.");
                }
            }

            _logger.LogInformation("Telling client {ClientId} to close its temporary projection window on display {DisplayIndex}", clientId, displayIndex);

            await _hubContext.Clients.Client(connectionId).SendAsync("CloseTemporaryProjectionWindow", displayIndex);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error telling client {ClientId} to close its temporary projection window on display {DisplayIndex}", clientId, displayIndex);
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task<Result<bool>> SendUpdatedProjectionProgramInfoToClientsAsync(Guid projectionProgramId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            IEnumerable<Client> clients = await ctx.ClientProjectionSettings
                .AsNoTracking()
                .TagWith("Kiosks that use a projection program, to send them its update")
                .TagWithCallSite()
                .Where(x => x.ProjectionProgramId == projectionProgramId)
                .Select(x => x.Client!)
                .Distinct()
                .ToListAsync();

            foreach (Client client in clients)
            {
                await SendProjectionProgramsToClientAsync(client);
            }

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task SetClientAvailableDmxDevicesAsync(Guid clientId, IEnumerable<string> dmxDevices)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            Client? client = await ctx.Clients
                .AsNoTracking()
                .TagWith("Client by id, to sync its available DMX devices")
                .TagWithCallSite()
                .Where(x => x.Id == clientId)
                .FirstOrDefaultAsync();

            if (client == null)
            {
                return;
            }

            List<ClientAvailableDmxDevice> existingDevices = await ctx.ClientAvailableDmxDevices
                .TagWith("DMX devices already recorded for the kiosk, tracked to sync with the reported ones")
                .TagWithCallSite()
                .Where(x => x.ClientId == clientId)
                .ToListAsync();

            foreach (ClientAvailableDmxDevice deviceFound in existingDevices)
            {
                if (!dmxDevices.Any(s => s.Equals(deviceFound.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    deviceFound.IsActive = false;
                }
            }

            uint deviceIndex = 0;

            foreach (string incoming in dmxDevices)
            {
                ClientAvailableDmxDevice? match = existingDevices.FirstOrDefault(x => x.Name.Equals(incoming, StringComparison.OrdinalIgnoreCase));

                bool shouldBePrimary = !existingDevices.Any(x => x.IsPrimaryDevice && x.DeviceIndex != deviceIndex) && deviceIndex == 0;

                if (match == null)
                {
                    ClientAvailableDmxDevice newDevice = new()
                    {
                        ClientId = clientId,
                        Name = incoming,
                        DeviceIndex = deviceIndex,
                        IsPrimaryDevice = shouldBePrimary,
                        IsActive = true
                    };

                    ctx.ClientAvailableDmxDevices.Add(newDevice);
                }
                else
                {
                    match.IsActive = true;
                    match.DeviceIndex = deviceIndex;
                    match.IsPrimaryDevice = shouldBePrimary;
                }

                deviceIndex++;
            }

            await ctx.SaveChangesAsync();

            _fleetEvents.Publish(client.CompanyId);

            _logger.LogInformation("Updated available DMX devices for client {ClientId}: {Devices}", clientId, string.Join(", ", dmxDevices));
        }
        catch (Exception ex)
        {
            _logger.LogError("Error setting client available DMX devices: {Message}", ex.Message);
        }
    }

    public async Task<Result<bool>> SetClientAvailableVideoDevicesAsync(Guid clientId, IEnumerable<ClientAvailableVideoDeviceDTO> devices)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            bool clientExists = await ctx.Clients
                .AsNoTracking()
                .TagWith("Whether the kiosk exists, before syncing its video devices")
                .TagWithCallSite()
                .Where(x => x.Id == clientId)
                .AnyAsync();

            if (!clientExists)
            {
                return Result<bool>.Fail("Client not found for the given client ID.");
            }

            List<ClientAvailableVideoDevice> existingDevices = await ctx.ClientAvailableVideoDevices
                .TagWith("Video devices already recorded for the kiosk, tracked to sync with the reported ones")
                .TagWithCallSite()
                .Where(x => x.ClientId == clientId)
                .ToListAsync();

            foreach (ClientAvailableVideoDevice deviceFound in existingDevices)
            {
                if (!devices.Any(d => d.DeviceName.Equals(deviceFound.DeviceName, StringComparison.OrdinalIgnoreCase)))
                {
                    deviceFound.IsActive = false;
                }
            }

            foreach (ClientAvailableVideoDeviceDTO incoming in devices)
            {
                ClientAvailableVideoDevice? match = existingDevices.FirstOrDefault(x => x.DeviceName.Equals(incoming.DeviceName, StringComparison.OrdinalIgnoreCase));

                if (match == null)
                {
                    ClientAvailableVideoDevice newDevice = new()
                    {
                        ClientId = clientId,
                        DeviceId = incoming.DeviceId,
                        DeviceName = incoming.DeviceName,
                        IsActive = true
                    };

                    ctx.ClientAvailableVideoDevices.Add(newDevice);
                }
                else
                {
                    match.IsActive = true;
                    match.DeviceId = incoming.DeviceId;
                }
            }

            await ctx.SaveChangesAsync();

            _logger.LogInformation("Updated available video devices for client {ClientId}: {Devices}", clientId, string.Join(", ", devices.Select(d => d.DeviceName)));

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            _logger.LogError("Error setting client available video devices: {Message}", ex.Message);
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task<Result<IEnumerable<ClientAvailableVideoDevice>>> GetClientAvailableVideoDevicesAsync(Guid clientId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            IEnumerable<ClientAvailableVideoDevice> devices = await ctx.ClientAvailableVideoDevices
                .AsNoTracking()
                .TagWith("Active video devices of a kiosk by name")
                .TagWithCallSite()
                .Where(x => x.ClientId == clientId)
                .Where(x => x.IsActive)
                .OrderBy(x => x.DeviceName)
                .ToListAsync();

            return Result<IEnumerable<ClientAvailableVideoDevice>>.Ok(devices);
        }
        catch (Exception ex)
        {
            return Result<IEnumerable<ClientAvailableVideoDevice>>.Fail(ex.Message);
        }
    }

    public async Task<Result<bool>> SetClientAvailableAudioDevicesAsync(Guid clientId, IEnumerable<ClientAvailableAudioDeviceDTO> devices)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            bool clientExists = await ctx.Clients
                .AsNoTracking()
                .TagWith("Whether the kiosk exists, before syncing its audio devices")
                .TagWithCallSite()
                .Where(x => x.Id == clientId)
                .AnyAsync();

            if (!clientExists)
            {
                return Result<bool>.Fail("Client not found for the given client ID.");
            }

            List<ClientAvailableAudioDevice> existingDevices = await ctx.ClientAvailableAudioDevices
                .TagWith("Audio devices already recorded for the kiosk, tracked to sync with the reported ones")
                .TagWithCallSite()
                .Where(x => x.ClientId == clientId)
                .ToListAsync();

            // Keyed on the Windows endpoint ID rather than the name: two identical monitors
            // report the same friendly name but always have distinct endpoint IDs.
            foreach (ClientAvailableAudioDevice deviceFound in existingDevices)
            {
                if (!devices.Any(d => d.Id.Equals(deviceFound.DeviceId, StringComparison.OrdinalIgnoreCase)))
                {
                    deviceFound.IsActive = false;
                }
            }

            foreach (ClientAvailableAudioDeviceDTO incoming in devices)
            {
                ClientAvailableAudioDevice? match = existingDevices.FirstOrDefault(x => x.DeviceId.Equals(incoming.Id, StringComparison.OrdinalIgnoreCase));

                if (match == null)
                {
                    ClientAvailableAudioDevice newDevice = new()
                    {
                        ClientId = clientId,
                        DeviceId = incoming.Id,
                        DeviceName = incoming.Name,
                        IsActive = true
                    };

                    ctx.ClientAvailableAudioDevices.Add(newDevice);
                    existingDevices.Add(newDevice);
                }
                else
                {
                    match.IsActive = true;
                    match.DeviceName = incoming.Name;
                }
            }

            await ctx.SaveChangesAsync();

            _logger.LogInformation("Updated available audio devices for client {ClientId}: {Devices}", clientId, string.Join(", ", devices.Select(d => d.Name)));

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error setting available audio devices for client {ClientId}", clientId);
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task<Result<IEnumerable<ClientAvailableAudioDevice>>> GetClientAvailableAudioDevicesAsync(Guid clientId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            IEnumerable<ClientAvailableAudioDevice> devices = await ctx.ClientAvailableAudioDevices
                .AsNoTracking()
                .TagWith("Active audio devices of a kiosk by name")
                .TagWithCallSite()
                .Where(x => x.ClientId == clientId)
                .Where(x => x.IsActive)
                .OrderBy(x => x.DeviceName)
                .ToListAsync();

            return Result<IEnumerable<ClientAvailableAudioDevice>>.Ok(devices);
        }
        catch (Exception ex)
        {
            return Result<IEnumerable<ClientAvailableAudioDevice>>.Fail(ex.Message);
        }
    }

    /// <summary>
    /// Saves which output device the client should keep as its Windows default (null clears it,
    /// leaving the default alone) and pushes it to the client straight away if it is connected.
    /// Data is true when the setting was delivered live, false when it will apply on next connect.
    /// </summary>
    public async Task<Result<bool>> SetClientPreferredAudioDeviceAsync(Guid clientId, string? deviceId, string? deviceName)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            Client? client = await ctx.Clients
                .TagWith("Kiosk by id, tracked to set its preferred audio device")
                .TagWithCallSite()
                .Where(x => x.Id == clientId)
                .FirstOrDefaultAsync();

            if (client == null)
            {
                return Result<bool>.Fail("Client not found for the given client ID.");
            }

            bool clearing = string.IsNullOrWhiteSpace(deviceId);

            client.PreferredAudioDeviceId = clearing ? null : deviceId;
            client.PreferredAudioDeviceName = clearing ? null : deviceName;

            await ctx.SaveChangesAsync();

            _logger.LogInformation("Set preferred audio device for client {ClientId} to {DeviceName} ({DeviceId})", clientId, client.PreferredAudioDeviceName, client.PreferredAudioDeviceId);

            Result<bool> connectedResult = await IsClientConnectedAsync(clientId);

            if (!connectedResult.IsSuccess || !connectedResult.Data || string.IsNullOrEmpty(client.MostRecentConnectionId))
            {
                return Result<bool>.Ok(false);
            }

            ClientAudioSettingsDTO settings = new()
            {
                PreferredDeviceId = client.PreferredAudioDeviceId,
                PreferredDeviceName = client.PreferredAudioDeviceName
            };

            await _hubContext.Clients.Client(client.MostRecentConnectionId).SendAsync("ReceiveAudioSettings", settings);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error setting preferred audio device for client {ClientId}", clientId);
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task<Result<ClientEqualiserStateDTO>> GetClientEqualiserAsync(Guid clientId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            Client? client = await ctx.Clients
                .AsNoTracking()
                .TagWith("Kiosk by id, for its music equaliser settings")
                .TagWithCallSite()
                .Where(x => x.Id == clientId)
                .FirstOrDefaultAsync();

            if (client == null)
            {
                return Result<ClientEqualiserStateDTO>.Fail("Client not found for the given client ID.");
            }

            Result<bool> connectedResult = await IsClientConnectedAsync(clientId);

            return Result<ClientEqualiserStateDTO>.Ok(ToEqualiserState(client, connectedResult.IsSuccess && connectedResult.Data));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error loading the equaliser for client {ClientId}", clientId);
            return Result<ClientEqualiserStateDTO>.Fail(ex.Message);
        }
    }

    /// <summary>
    /// Saves the kiosk's music equaliser (clamped to +/-12 dB) and sends it straight to the kiosk if
    /// it's connected. The returned state says whether it's playing with it now, or will on reconnect
    /// or after an update.
    /// </summary>
    public async Task<Result<ClientEqualiserStateDTO>> SetClientEqualiserAsync(Guid clientId, MusicEqualiserSettings settings)
    {
        try
        {
            MusicEqualiserSettings clamped = settings.Clamp();

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            Client? client = await ctx.Clients
                .TagWith("Kiosk by id, tracked to save its music equaliser settings")
                .TagWithCallSite()
                .Where(x => x.Id == clientId)
                .FirstOrDefaultAsync();

            if (client == null)
            {
                return Result<ClientEqualiserStateDTO>.Fail("Client not found for the given client ID.");
            }

            client.EqBassDb = clamped.BassDb;
            client.EqMidDb = clamped.MidDb;
            client.EqTrebleDb = clamped.TrebleDb;

            await ctx.SaveChangesAsync();

            _logger.LogInformation("Set music equaliser for client {ClientId}: bass {BassDb} dB, mid {MidDb} dB, treble {TrebleDb} dB", clientId, clamped.BassDb, clamped.MidDb, clamped.TrebleDb);

            _equaliserEvents.Publish(clientId);

            Result<bool> connectedResult = await IsClientConnectedAsync(clientId);
            bool connected = connectedResult.IsSuccess && connectedResult.Data && !string.IsNullOrEmpty(client.MostRecentConnectionId);

            ClientEqualiserStateDTO state = ToEqualiserState(client, connected);

            // An outdated kiosk has no handler for it, so don't bother sending; it gets the stored
            // values on its first connect after updating.
            if (state.Status == EqualiserApplyStatus.Applied)
            {
                await _hubContext.Clients.Client(client.MostRecentConnectionId!).SendAsync(ClientHubMethods.ReceiveEqualiserSettings, clamped);
            }

            return Result<ClientEqualiserStateDTO>.Ok(state);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error setting the music equaliser for client {ClientId}", clientId);
            return Result<ClientEqualiserStateDTO>.Fail(ex.Message);
        }
    }

    private static ClientEqualiserStateDTO ToEqualiserState(Client client, bool connected) => new()
    {
        ClientId = client.Id,
        ClientName = client.Name,
        Settings = new MusicEqualiserSettings(client.EqBassDb, client.EqMidDb, client.EqTrebleDb),
        IsConnected = connected,
        IsSupported = MusicEqualiserSettings.IsSupportedBy(client.ReportedClientVersion),
        ReportedVersion = client.ReportedClientVersion
    };

    public async Task<Result<IEnumerable<string>>> GetAllActiveVideoDeviceNamesAsync()
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            IEnumerable<string> deviceNames = await ctx.ClientAvailableVideoDevices
                .AsNoTracking()
                .TagWith("Distinct names of all active video devices across kiosks")
                .TagWithCallSite()
                .Where(x => x.IsActive)
                .Select(x => x.DeviceName)
                .Distinct()
                .OrderBy(x => x)
                .ToListAsync();

            return Result<IEnumerable<string>>.Ok(deviceNames);
        }
        catch (Exception ex)
        {
            return Result<IEnumerable<string>>.Fail(ex.Message);
        }
    }

    public async Task<Result<IEnumerable<ActiveVideoDeviceInfoDTO>>> GetAllActiveVideoDevicesWithClientNamesAsync()
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            IEnumerable<ActiveVideoDeviceInfoDTO> devices = await ctx.ClientAvailableVideoDevices
                .AsNoTracking()
                .TagWith("Active video devices joined to their kiosk names")
                .TagWithCallSite()
                .Where(x => x.IsActive)
                .Join(ctx.Clients,
                    device => device.ClientId,
                    client => client.Id,
                    (device, client) => new ActiveVideoDeviceInfoDTO
                    {
                        ClientId = client.Id,
                        ClientName = client.Name,
                        DeviceName = device.DeviceName
                    })
                .OrderBy(x => x.ClientName)
                .ThenBy(x => x.DeviceName)
                .ToListAsync();

            return Result<IEnumerable<ActiveVideoDeviceInfoDTO>>.Ok(devices);
        }
        catch (Exception ex)
        {
            return Result<IEnumerable<ActiveVideoDeviceInfoDTO>>.Fail(ex.Message);
        }
    }

    public async Task<Result<bool>> StartVideoPublisherOnClientAsync(Guid clientId, string publisherToken)
    {
        return await SendVideoPublisherCommandAsync(clientId, "StartVideoPublisher", publisherToken);
    }

    public async Task<Result<bool>> StopVideoPublisherOnClientAsync(Guid clientId)
    {
        return await SendVideoPublisherCommandAsync(clientId, "StopVideoPublisher", commandArgument: null);
    }

    // Covers a relaunch plus reconnect with room to spare, so a double-click or an impatient
    // second attempt can't stack restarts. Repeated quick exits would otherwise trip the
    // Watchdog's crash-loop guard on kiosks whose Watchdog predates the restart exit code.
    private static readonly TimeSpan RestartCooldown = TimeSpan.FromSeconds(60);

    // How long to wait for the kiosk to acknowledge before reporting that it didn't respond.
    private static readonly TimeSpan RestartAcknowledgementTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Tells a connected kiosk client to restart, either just the Lanyard Client application
    /// (the Watchdog relaunches it) or the whole PC, and waits for the kiosk to acknowledge.
    /// Fails rather than queueing if the client is offline: MostRecentConnectionId outlives
    /// the connection, so a send to it would silently go nowhere. The acknowledgement is a
    /// SignalR client result, so a kiosk built before remote restart existed (no handler)
    /// comes back as a failure instead of a false "restart sent".
    /// </summary>
    public async Task<Result<bool>> RestartClientAsync(Guid clientId, ClientRestartType restartType)
    {
        try
        {
            if (!Enum.IsDefined(restartType))
            {
                return Result<bool>.Fail("Unknown restart type.");
            }

            Result<Client?> getResult = await GetClientFromIdAsync(clientId);

            if (!getResult.IsSuccess || getResult.Data == null)
            {
                return Result<bool>.Fail("Failed to get client.");
            }

            Result<bool> connectedResult = await IsClientConnectedAsync(clientId);

            if (!connectedResult.IsSuccess)
            {
                return Result<bool>.Fail(connectedResult.Error!);
            }

            string? connectionId = getResult.Data.MostRecentConnectionId;

            if (!connectedResult.Data || string.IsNullOrEmpty(connectionId))
            {
                return Result<bool>.Fail("Client is not currently connected.");
            }

            (string, Guid) cooldownKey = ("RemoteRestartCooldown", clientId);

            if (_cache.TryGetValue(cooldownKey, out _))
            {
                return Result<bool>.Fail("This client was restarted less than a minute ago. Give it a moment to come back before trying again.");
            }

            _logger.LogInformation("Sending {RestartType} restart command to client {ClientId}", restartType, clientId);

            bool accepted;

            using (CancellationTokenSource timeout = new(RestartAcknowledgementTimeout))
            {
                try
                {
                    accepted = await _hubContext.Clients.Client(connectionId).InvokeAsync<bool>("RestartClient", restartType, timeout.Token);
                }
                catch (Exception ex) when (timeout.EndedKioskCall(ex))
                {
                    _logger.LogWarning("Client {ClientId} did not acknowledge the {RestartType} restart command in time", clientId, restartType);
                    return Result<bool>.Fail("The client didn't respond to the restart request. It may be frozen; restart it at the kiosk.");
                }
                catch (HubException ex)
                {
                    // Raised when the kiosk has no RestartClient handler to return a result,
                    // i.e. it's running a client version from before remote restart.
                    _logger.LogWarning("Client {ClientId} rejected the {RestartType} restart command: {Error}", clientId, restartType, ex.Message);
                    return Result<bool>.Fail("This client's version doesn't support remote restart. Restart it at the kiosk once to update it.");
                }
            }

            if (!accepted)
            {
                _logger.LogWarning("Client {ClientId} refused the {RestartType} restart command", clientId, restartType);
                return Result<bool>.Fail("The client refused the restart request.");
            }

            _cache.Set(cooldownKey, true, RestartCooldown);

            _logger.LogInformation("Client {ClientId} accepted the {RestartType} restart command", clientId, restartType);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending {RestartType} restart command to client {ClientId}", restartType, clientId);
            return Result<bool>.Fail(ex.Message);
        }
    }

    // The kiosk only fetches its feed before answering (the download carries on afterwards), so
    // this is the time for one round trip to the server plus a little slack.
    private static readonly TimeSpan UpdateCheckAcknowledgementTimeout = TimeSpan.FromSeconds(30);

    public async Task<Result<bool>> RequestUpdateCheckAsync(Guid clientId)
    {
        try
        {
            Result<Client?> getResult = await GetClientFromIdAsync(clientId);

            if (!getResult.IsSuccess || getResult.Data == null)
            {
                return Result<bool>.Fail("Failed to get client.");
            }

            Result<bool> connectedResult = await IsClientConnectedAsync(clientId);

            if (!connectedResult.IsSuccess)
            {
                return Result<bool>.Fail(connectedResult.Error!);
            }

            string? connectionId = getResult.Data.MostRecentConnectionId;

            if (!connectedResult.Data || string.IsNullOrEmpty(connectionId))
            {
                return Result<bool>.Fail("Client is not currently connected. It will check for updates the next time it starts.");
            }

            _logger.LogInformation("Asking client {ClientId} to check for updates", clientId);

            bool updating;

            using (CancellationTokenSource timeout = new(UpdateCheckAcknowledgementTimeout))
            {
                try
                {
                    updating = await _hubContext.Clients.Client(connectionId).InvokeAsync<bool>(ClientHubEvents.CheckForUpdates, timeout.Token);
                }
                catch (Exception ex) when (timeout.EndedKioskCall(ex))
                {
                    _logger.LogWarning("Client {ClientId} did not answer the update check in time", clientId);
                    return Result<bool>.Fail("The client didn't answer in time. Try again, or restart it.");
                }
                catch (HubException ex)
                {
                    // No CheckForUpdates handler: a kiosk older than this feature.
                    _logger.LogWarning("Client {ClientId} rejected the update check: {Error}", clientId, ex.Message);
                    return Result<bool>.Fail("This client's version can't check for updates on request. Restart it instead; it checks every time it starts.");
                }
            }

            _logger.LogInformation("Client {ClientId} answered the update check: {Updating}", clientId, updating ? "updating" : "already on its target version");

            return Result<bool>.Ok(updating);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error asking client {ClientId} to check for updates", clientId);
            return Result<bool>.Fail(ex.Message);
        }
    }

    private async Task<Result<bool>> SendVideoPublisherCommandAsync(Guid clientId, string commandName, string? commandArgument)
    {
        try
        {
            Result<Client?> getResult = await GetClientFromIdAsync(clientId);

            if (!getResult.IsSuccess || getResult.Data == null)
            {
                return Result<bool>.Fail("Failed to get client.");
            }

            string? connectionId = getResult.Data.MostRecentConnectionId;

            if (string.IsNullOrEmpty(connectionId))
            {
                return Result<bool>.Fail("Client has no active connection.");
            }

            if (commandArgument == null)
            {
                await _hubContext.Clients.Client(connectionId).SendAsync(commandName);
            }
            else
            {
                await _hubContext.Clients.Client(connectionId).SendAsync(commandName, commandArgument);
            }

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task<Result<IEnumerable<ClientAvailableDmxDevice>>> GetClientAvailableDmxDevicesAsync(Guid clientId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            IEnumerable<ClientAvailableDmxDevice> devices = await ctx.ClientAvailableDmxDevices
                .AsNoTracking()
                .TagWith("Active DMX devices of a kiosk in index order")
                .TagWithCallSite()
                .Where(x => x.ClientId == clientId)
                .Where(x => x.IsActive)
                .OrderBy(x => x.DeviceIndex)
                .ToListAsync();

            return Result<IEnumerable<ClientAvailableDmxDevice>>.Ok(devices);
        }
        catch (Exception ex)
        {
            return Result<IEnumerable<ClientAvailableDmxDevice>>.Fail(ex.Message);
        }
    }

    public async Task<Result<bool>> SetClientPrimaryDmxDeviceAsync(Guid clientId, Guid deviceId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            List<ClientAvailableDmxDevice> devices = await ctx.ClientAvailableDmxDevices
                .TagWith("DMX devices of the kiosk, tracked to set the primary one")
                .TagWithCallSite()
                .Where(x => x.ClientId == clientId)
                .ToListAsync();

            foreach (ClientAvailableDmxDevice device in devices)
            {
                device.IsPrimaryDevice = device.Id == deviceId;
            }

            await ctx.SaveChangesAsync();

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task<Result<bool>> RemoveClientPrimaryDevice(Guid clientId, Guid deviceId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            List<ClientAvailableDmxDevice> devices = await ctx.ClientAvailableDmxDevices
                .TagWith("DMX devices of the kiosk, tracked to clear the primary flag")
                .TagWithCallSite()
                .Where(x => x.ClientId == clientId)
                .ToListAsync();

            ClientAvailableDmxDevice? device = devices.FirstOrDefault(x => x.Id == deviceId);

            if (device != null)
            {
                device.IsPrimaryDevice = false;

                await ctx.SaveChangesAsync();

                return Result<bool>.Ok(true);
            }

            return Result<bool>.Fail("Device not found.");
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task<Result<ClientDmxSettingsDTO?>> GetClientDmxSettings(Guid clientId)
    {
        try
        {
            await using ApplicationDbContext context = await _factory.CreateDbContextAsync();

            ClientDmxSettingsDTO? settings = await context.ClientAvailableDmxDevices
                .AsNoTracking()
                .TagWith("Active primary DMX device settings of a kiosk")
                .TagWithCallSite()
                .Where(s => s.ClientId == clientId)
                .Where(x => x.IsPrimaryDevice == true || context.ClientAvailableDmxDevices
                    .Any(y => y.ClientId == clientId && y.IsPrimaryDevice == true) == false)
                .Select(s => new ClientDmxSettingsDTO
                {
                    DmxUsbDeviceIndex = s.DeviceIndex,
                    IsActive = s.IsActive
                })
                .Where(x => x.IsActive == true)
                .FirstOrDefaultAsync();

            return Result<ClientDmxSettingsDTO?>.Ok(settings);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving DMX settings for client {ClientId}", clientId);
            return Result<ClientDmxSettingsDTO?>.Fail("An error occurred while retrieving DMX settings.");
        }
    }
}
