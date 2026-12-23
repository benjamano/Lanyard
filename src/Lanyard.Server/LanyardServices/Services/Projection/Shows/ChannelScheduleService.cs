using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Projection.Shows;

/// <summary>A display's channel: its usual show and its dayparts, for the schedule editor.</summary>
public sealed record DisplayChannel(ClientProjectionSettings Settings, List<ClientProjectionScheduleSlot> Slots);

public interface IChannelScheduleService
{
    Task<Result<DisplayChannel>> GetChannelAsync(Guid settingsId);

    /// <summary>Replaces the display's dayparts, in the order given. Screens pick the change up at their next scene.</summary>
    Task<Result<bool>> SaveSlotsAsync(Guid settingsId, IReadOnlyList<ClientProjectionScheduleSlot> slots);
}

public sealed class ChannelScheduleService(
    IDbContextFactory<ApplicationDbContext> factory,
    IProjectionProgramRunnerService runner,
    ILogger<ChannelScheduleService> logger) : IChannelScheduleService
{
    public const int MaxSlots = 30;

    public async Task<Result<DisplayChannel>> GetChannelAsync(Guid settingsId)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            ClientProjectionSettings? settings = await ctx.ClientProjectionSettings
                .AsNoTracking()
                .TagWith("A screen's projection settings with its default show, to load its channel")
                .TagWithCallSite()
                .Include(s => s.ProjectionProgram)
                .FirstOrDefaultAsync(s => s.Id == settingsId && s.IsActive);

            if (settings is null)
            {
                return Result<DisplayChannel>.Fail("That screen isn't set up any more.");
            }

            List<ClientProjectionScheduleSlot> slots = await ctx.ClientProjectionScheduleSlots
                .AsNoTracking()
                .TagWith("A screen's active schedule slots with their shows, in order")
                .TagWithCallSite()
                .Include(s => s.ProjectionProgram)
                .Where(s => s.ClientProjectionSettingsId == settingsId && s.IsActive)
                .OrderBy(s => s.SortOrder)
                .ToListAsync();

            return Result<DisplayChannel>.Ok(new DisplayChannel(settings, slots));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Couldn't load the schedule for projection settings {SettingsId}", settingsId);
            return Result<DisplayChannel>.Fail($"Couldn't load the schedule: {ex.Message}");
        }
    }

    public async Task<Result<bool>> SaveSlotsAsync(Guid settingsId, IReadOnlyList<ClientProjectionScheduleSlot> slots)
    {
        try
        {
            if (slots.Count > MaxSlots)
            {
                return Result<bool>.Fail($"A screen can have at most {MaxSlots} times in its schedule.");
            }

            for (int i = 0; i < slots.Count; i++)
            {
                if ((slots[i].Days & (int)ShowDays.Every) == 0)
                {
                    return Result<bool>.Fail($"Time {i + 1}: choose at least one day.");
                }

                if (slots[i].ProjectionProgramId == Guid.Empty)
                {
                    return Result<bool>.Fail($"Time {i + 1}: choose a show.");
                }
            }

            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            ClientProjectionSettings? settings = await ctx.ClientProjectionSettings
                .AsNoTracking()
                .TagWith("A screen's projection settings with its kiosk, before saving its schedule")
                .TagWithCallSite()
                .Include(s => s.Client)
                .FirstOrDefaultAsync(s => s.Id == settingsId && s.IsActive);

            if (settings?.Client is null)
            {
                return Result<bool>.Fail("That screen isn't set up any more.");
            }

            HashSet<Guid> showIds = [.. slots.Select(s => s.ProjectionProgramId)];

            int found = await ctx.ProjectionPrograms.AsNoTracking().TagWith("How many of the scheduled shows exist in the kiosk's company (validation on save)").TagWithCallSite()
                .CountAsync(p => showIds.Contains(p.Id) && p.IsActive && p.CompanyId == settings.Client.CompanyId);

            if (found != showIds.Count)
            {
                return Result<bool>.Fail("A show in the schedule doesn't exist any more. Choose another.");
            }

            int published = await ctx.ProjectionPrograms.AsNoTracking().TagWith("How many of the scheduled shows have a published revision (validation on save)").TagWithCallSite()
                .CountAsync(p => showIds.Contains(p.Id) && p.Revisions.Any(r => r.IsActive && r.State == ShowRevisionState.Published));

            if (published != showIds.Count)
            {
                return Result<bool>.Fail("A show in the schedule hasn't been published yet, so a screen can't play it. Publish it first.");
            }

            List<ClientProjectionScheduleSlot> existing = await ctx.ClientProjectionScheduleSlots
                .TagWith("A screen's current active schedule slots, to retire them when the schedule is saved")
                .TagWithCallSite()
                .Where(s => s.ClientProjectionSettingsId == settingsId && s.IsActive)
                .ToListAsync();

            foreach (ClientProjectionScheduleSlot old in existing)
            {
                old.IsActive = false;
            }

            for (int i = 0; i < slots.Count; i++)
            {
                ctx.ClientProjectionScheduleSlots.Add(new ClientProjectionScheduleSlot
                {
                    Id = Guid.NewGuid(),
                    ClientProjectionSettingsId = settingsId,
                    ProjectionProgramId = slots[i].ProjectionProgramId,
                    Days = slots[i].Days & (int)ShowDays.Every,
                    StartTime = slots[i].StartTime,
                    EndTime = slots[i].EndTime,
                    SortOrder = i,
                    IsActive = true,
                });
            }

            await ctx.SaveChangesAsync();

            logger.LogInformation("Saved {SlotCount} schedule times for client {ClientId} display {DisplayIndex}", slots.Count, settings.ClientId, settings.DisplayIndex);

            runner.ChannelChanged(settings.ClientId, settings.DisplayIndex);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Couldn't save the schedule for projection settings {SettingsId}", settingsId);
            return Result<bool>.Fail($"Couldn't save the schedule: {ex.Message}");
        }
    }
}
