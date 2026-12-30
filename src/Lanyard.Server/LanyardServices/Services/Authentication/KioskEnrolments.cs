using System.Collections.Concurrent;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Authentication;

public enum KioskEnrolmentStanding
{
    Stands,

    /// <summary>The credential was changed for a new one. What was given under it works for up to a day more.</summary>
    Renewed,

    Ended,

    /// <summary>It couldn't be read. Nothing given under it works until it can be, but it may well stand.</summary>
    Unknown
}

/// <summary>Which kiosks' enrolments stand, held in memory so it can be asked each time a page's token is used.</summary>
public interface IKioskEnrolments
{
    /// <summary>
    /// The enrolment something was given to a kiosk under, and when. With none, it goes by what has become
    /// of the kiosk's enrolments since then, and stands for a kiosk that has never had one.
    /// </summary>
    KioskEnrolmentStanding Look(Guid clientId, Guid? credentialId, DateTime givenUtc);

    /// <summary>A kiosk's enrolment has just changed. Takes effect before this returns.</summary>
    Task ChangedAsync(Guid clientId);

    Task RefreshAsync(CancellationToken cancellationToken = default);
}

public sealed class KioskEnrolments(ISystemDbContextFactory factory, TimeProvider timeProvider, ILogger<KioskEnrolments> logger) : IKioskEnrolments
{
    /// <summary>Long enough for the kiosk to open its pages again under the new credential.</summary>
    public static readonly TimeSpan RenewedFor = TimeSpan.FromHours(24);

    private static readonly TimeSpan AskAgainAfter = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(5);

    // One reader at a time, so one that began before a change can't put back what it was.
    private readonly SemaphoreSlim _reading = new(1, 1);
    private readonly Lock _asking = new();
    private DateTimeOffset _lastAsked = DateTimeOffset.MinValue;

    // A kiosk that never had an enrolment isn't here. One whose enrolments couldn't be read is null.
    private volatile ConcurrentDictionary<Guid, Kiosk?>? _kiosks;

    // Until when each works: always for one that stands, and never for one that ended.
    private sealed record Kiosk(IReadOnlyDictionary<Guid, DateTime> Until, bool AnyStands, IReadOnlyList<(DateTime EndedUtc, DateTime Until)> Ended)
    {
        public DateTime UntilWithNone(DateTime givenUtc) =>
            AnyStands ? Ended.Where(x => x.EndedUtc >= givenUtc).Select(x => x.Until).DefaultIfEmpty(DateTime.MaxValue).Min() : DateTime.MinValue;
    }

    private sealed record Row(Guid Id, Guid ClientId, bool IsActive, DateTime ActivatedUtc, DateTime? RevokedUtc, string? RevokeReason);

    public KioskEnrolmentStanding Look(Guid clientId, Guid? credentialId, DateTime givenUtc)
    {
        if (Find(clientId, credentialId, givenUtc) is KioskEnrolmentStanding known)
        {
            return known;
        }

        // Only a token this server signed gets this far, so it's one that hasn't been read yet. Whoever
        // asks can't wait for a task. Rare: it's all read as the server starts.
        lock (_asking)
        {
            if (Find(clientId, credentialId, givenUtc) is KioskEnrolmentStanding readMeanwhile)
            {
                return readMeanwhile;
            }

            if ((timeProvider.GetUtcNow() - _lastAsked).Duration() < AskAgainAfter)
            {
                return KioskEnrolmentStanding.Unknown;
            }

            try
            {
                using CancellationTokenSource timeout = new(AnswerWithin);
                Task.Run(() => RefreshAsync(timeout.Token)).GetAwaiter().GetResult();

                return Find(clientId, credentialId, givenUtc) ?? KioskEnrolmentStanding.Ended;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Couldn't read which kiosks are enrolled");
                return KioskEnrolmentStanding.Unknown;
            }
            finally
            {
                _lastAsked = timeProvider.GetUtcNow();
            }
        }
    }

    // Null when it hasn't been read.
    private KioskEnrolmentStanding? Find(Guid clientId, Guid? credentialId, DateTime givenUtc)
    {
        if (_kiosks is not { } kiosks)
        {
            return null;
        }

        if (!kiosks.TryGetValue(clientId, out Kiosk? kiosk))
        {
            return credentialId is null ? KioskEnrolmentStanding.Stands : null;
        }

        if (kiosk is null)
        {
            return null;
        }

        DateTime until = kiosk.UntilWithNone(givenUtc);

        if (credentialId is Guid id && !kiosk.Until.TryGetValue(id, out until))
        {
            return null;
        }

        return until == DateTime.MaxValue ? KioskEnrolmentStanding.Stands
            : timeProvider.GetUtcNow().UtcDateTime < until ? KioskEnrolmentStanding.Renewed
            : KioskEnrolmentStanding.Ended;
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await _reading.WaitAsync(cancellationToken);

        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(cancellationToken);

            List<Row> rows = await Rows(ctx.ClientCredentials
                .AsNoTracking()
                .TagWith("Every kiosk's enrolments, to know which stand each time one of their pages is used")
                .TagWithCallSite()).ToListAsync(cancellationToken);

            _kiosks = new(rows.GroupBy(x => x.ClientId).ToDictionary(x => x.Key, x => (Kiosk?)Resolve([.. x])));
        }
        finally
        {
            _reading.Release();
        }
    }

    public async Task ChangedAsync(Guid clientId)
    {
        await _reading.WaitAsync();

        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            List<Row> rows = await Rows(ctx.ClientCredentials
                .AsNoTracking()
                .TagWith("One kiosk's enrolments, just after they changed")
                .TagWithCallSite()
                .Where(x => x.ClientId == clientId)).ToListAsync();

            if (rows.Count == 0)
            {
                _kiosks?.TryRemove(clientId, out _);
            }
            else
            {
                _kiosks?[clientId] = Resolve(rows);
            }
        }
        catch (Exception ex)
        {
            _kiosks?[clientId] = null;
            logger.LogError(ex, "Couldn't read the enrolments of kiosk {ClientId} after they changed", clientId);
        }
        finally
        {
            _reading.Release();
        }
    }

    // One waiting for the kiosk to confirm it has had nothing given under it yet.
    private static IQueryable<Row> Rows(IQueryable<ClientCredential> credentials) =>
        credentials.Where(x => x.ActivatedUtc != null)
            .Select(x => new Row(x.Id, x.ClientId, x.IsActive, x.ActivatedUtc!.Value, x.RevokedUtc, x.RevokeReason));

    private static Kiosk Resolve(List<Row> rows)
    {
        bool anyStands = rows.Any(x => x.IsActive);
        List<Row> ended = [.. rows.Where(x => !x.IsActive)];

        // Changing a credential starts the new one at the moment it ends the old, so it goes by that as well as
        // the reason. Only while the one it was changed for stands, or was changed in turn.
        bool WasRenewed(Row row, int left) =>
            left > 0
            && row.RevokeReason == KioskCredentialService.RenewedReason
            && rows.Any(x => x.Id != row.Id && x.ActivatedUtc == row.RevokedUtc && (x.IsActive || WasRenewed(x, left - 1)));

        DateTime Until(Row row) =>
            row.IsActive ? DateTime.MaxValue
            : WasRenewed(row, ended.Count) ? row.RevokedUtc!.Value + RenewedFor
            : DateTime.MinValue;

        return new Kiosk(rows.ToDictionary(x => x.Id, Until), anyStands, [.. ended.Select(x => (x.RevokedUtc ?? DateTime.MaxValue, Until(x)))]);
    }
}

/// <summary>Reads the enrolments before the server answers anybody, then about once a minute.</summary>
public sealed class KioskEnrolmentsHostedService(IKioskEnrolments enrolments, TimeProvider timeProvider, ILogger<KioskEnrolmentsHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await ReadAsync(cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using PeriodicTimer timer = new(Every, timeProvider);

            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await ReadAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
    }

    private async Task ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            await enrolments.RefreshAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Couldn't read which kiosks are enrolled");
        }
    }
}
