using Lanyard.Application.Services.OperationsAlerts;
using Lanyard.Application.SignalR;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Contracts;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.Kiosk;
using Lanyard.Shared.SignalR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Clients;

public interface IKioskSelfTestExecutor
{
    /// <summary>
    /// Tests a connected kiosk, stores the result and raises or clears its alert. The caller has checked
    /// that the kiosk is theirs to test, and holds <see cref="IClientDiagnosticsStore.TryBeginSelfTest"/>.
    /// </summary>
    Task<ClientSelfTestRun> RunAsync(Client kiosk, SelfTestParts parts, string? requestedByUserId, bool isNightly, CancellationToken cancellationToken = default);

    /// <summary>Lists a nightly test that couldn't start, and why.</summary>
    Task RecordSkippedAsync(Client kiosk, string reason);

    /// <summary>Clears the kiosk's alert, for when its nightly test is turned off.</summary>
    Task ClearAlertAsync(Client kiosk);
}

/// <summary>
/// What a self-test somebody runs and the nightly one share. The kiosk tests its own equipment,
/// through a SignalR client result; the server then checks its camera.
/// </summary>
public class KioskSelfTestExecutor(
    IHubContext<SignalRControlHub> hubContext,
    IKioskCameraCheck cameras,
    IOperationsAlertWriter alerts,
    ISystemDbContextFactory factory,
    IKioskFleetEventBus fleetEvents,
    TimeProvider timeProvider,
    ILogger<KioskSelfTestExecutor> logger) : IKioskSelfTestExecutor
{
    // The kiosk gives each group of checks at most 8s and runs them side by side.
    public static readonly TimeSpan DefaultReplyTimeout = TimeSpan.FromSeconds(20);

    /// <summary>How long to wait for the kiosk's checklist. Settable so tests needn't wait 20 seconds.</summary>
    public TimeSpan ReplyTimeout { get; set; } = DefaultReplyTimeout;

    /// <summary>Whether a kiosk's connection is still there. Settable for the tests.</summary>
    public Func<string, bool> IsConnected { get; set; } = id => SignalRControlHub.ConnectedIds.Contains(id);

    private const string ServerRestarted = "The server restarted during the test.";
    private const string WentOffline = "The kiosk went offline during the test.";

    public static string AlertKey(Guid clientId) => $"kiosk-self-test:{clientId}";

    public async Task<ClientSelfTestRun> RunAsync(Client kiosk, SelfTestParts parts, string? requestedByUserId, bool isNightly, CancellationToken cancellationToken = default)
    {
        ClientSelfTestRun run = NewRun(kiosk, isNightly);
        run.RequestedByUserId = requestedByUserId;
        run.Parts = parts;
        run.FlashRequested = parts.HasFlag(SelfTestParts.Flash);

        logger.LogInformation("Self-test {RunId} on client {ClientId} started: {Parts}, nightly {IsNightly}, by {UserId}", run.Id, kiosk.Id, parts, isNightly, requestedByUserId);

        try
        {
            // For the camera too: it answers after sending which ones are plugged in now.
            await AskKioskAsync(kiosk.MostRecentConnectionId, run, parts, cancellationToken);

            // One that didn't answer has a bigger problem than its camera.
            if (run.Status == ClientSelfTestStatus.Completed && parts.HasFlag(SelfTestParts.Camera))
            {
                AddChecks(run, await cameras.CheckAsync(kiosk.Id, cancellationToken));
                Finish(run, ClientSelfTestStatus.Completed, null);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Finish(run, ClientSelfTestStatus.Failed, ServerRestarted);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Self-test {RunId} on client {ClientId} failed", run.Id, kiosk.Id);
            Finish(run, ClientSelfTestStatus.Failed, "The self-test couldn't be finished. Try again.");
        }

        bool wentOffline = kiosk.MostRecentConnectionId is not string connection || !IsConnected(connection);

        if (wentOffline && !Passed(run) && !cancellationToken.IsCancellationRequested)
        {
            Finish(run, ClientSelfTestStatus.Failed, WentOffline);
        }

        await SaveAsync(run);

        logger.LogInformation("Self-test {RunId} on client {ClientId} ended {Status} with {CheckCount} checks", run.Id, kiosk.Id, run.Status, run.Checks.Count);

        // A kiosk that went offline has its own alert, and the server stopping isn't the kiosk's fault.
        if (!wentOffline && !cancellationToken.IsCancellationRequested)
        {
            await UpdateAlertAsync(kiosk, run);
        }

        return run;
    }

    public async Task RecordSkippedAsync(Client kiosk, string reason)
    {
        ClientSelfTestRun run = NewRun(kiosk, isNightly: true);
        run.Parts = kiosk.NightlyTestParts;
        run.ClientVersion = kiosk.ReportedClientVersion;
        Finish(run, ClientSelfTestStatus.Skipped, reason);

        await SaveAsync(run);

        logger.LogInformation("Skipped the nightly self-test of client {ClientId}: {Reason}", kiosk.Id, reason);
    }

    public async Task ClearAlertAsync(Client kiosk) => await ResolveAsync(kiosk, "The nightly self-test was turned off.");

    private async Task UpdateAlertAsync(Client kiosk, ClientSelfTestRun run)
    {
        if (!Passed(run))
        {
            if (!run.IsNightly)
            {
                return;
            }

            Result<OperationsAlertRaiseOutcome> raised = await alerts.RaiseAsync(new OperationsAlertRaise(
                kiosk.CompanyId, kiosk.LocationId, OperationsAlertType.KioskSelfTestFailed, OperationsAlertSeverity.Warning,
                AlertKey(kiosk.Id), $"{kiosk.Name} failed its nightly self-test",
                run.Status == ClientSelfTestStatus.Completed ? KioskSelfTestCatalogue.Problems(run.Checks, SelfTestOutcome.Fail) : run.Error,
                $"/manage/clients/{kiosk.Id}?section=self-test", SubjectClientId: kiosk.Id, NotifyTopic: NotificationTopic.KioskSelfTestFailed));

            if (!raised.IsSuccess)
            {
                logger.LogWarning("Couldn't raise the self-test alert for client {ClientId}: {Error}", kiosk.Id, raised.Error);
            }
        }
        else if (await EverythingHasPassedSinceAsync(run))
        {
            await ResolveAsync(kiosk, "A self-test passed.");
        }
    }

    // A pass clears the alert only once everything that failed at night has passed since: a beep is
    // skipped while music plays, and somebody may have tested only the camera.
    private async Task<bool> EverythingHasPassedSinceAsync(ClientSelfTestRun run)
    {
        await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

        // What failed before the last alert was resolved has been dealt with, whether or not it ever passed.
        string alertKey = AlertKey(run.ClientId);
        DateTime? dealtWithUtc = await ctx.OperationsAlerts
            .TagWith("When a kiosk's last self-test alert was resolved, so failures from before it don't count")
            .TagWithCallSite()
            .Where(x => x.CompanyId == run.CompanyId && x.DedupKey == alertKey && x.Status == OperationsAlertStatus.Resolved)
            .MaxAsync(x => x.ResolvedAtUtc);

        List<ClientSelfTestRun> runs = await ctx.ClientSelfTestRuns
            .AsNoTracking()
            .TagWith("A kiosk's self-tests since its last alert was resolved, to see whether everything that failed has passed since")
            .TagWithCallSite()
            .Include(x => x.Checks)
            .Where(x => x.ClientId == run.ClientId && x.Status != ClientSelfTestStatus.Skipped && (dealtWithUtc == null || x.CompletedAtUtc > dealtWithUtc))
            .OrderBy(x => x.RequestedAtUtc)
            .ToListAsync();

        List<int> failures = [.. Enumerable.Range(0, runs.Count).Where(i => RaisedAnAlert(runs[i]))];

        return failures.Count == 0 ? run.IsNightly : failures.All(i => HasPassedSince(runs, i));
    }

    private static bool RaisedAnAlert(ClientSelfTestRun run) => run.IsNightly && !Passed(run) && run.Error is not (ServerRestarted or WentOffline);

    private static bool HasPassedSince(List<ClientSelfTestRun> runs, int failed)
    {
        IEnumerable<int> later = Enumerable.Range(failed + 1, runs.Count - failed - 1).Where(i => runs[i].Status == ClientSelfTestStatus.Completed);

        // One that never finished says nothing about what's wrong, so what a later one found has to have passed too.
        return runs[failed].Status == ClientSelfTestStatus.Completed
            ? runs[failed].Checks.Where(x => x.Outcome == SelfTestOutcome.Fail).All(x => later.Any(i => Clears(runs[i], x.Key)))
            : later.Any(i => (runs[i].IsNightly || Tested(runs[i]).HasFlag(Tested(runs[failed]))) && HasPassedSince(runs, i));
    }

    private static bool Clears(ClientSelfTestRun run, string key)
    {
        // A nightly test needn't cover what's no longer picked.
        if (!Tested(run).HasFlag(SelfTestPicks.PartOf(key)))
        {
            return run.IsNightly;
        }

        // Checks that time out together are listed as one, so a missing one only counts if nothing failed.
        return run.Checks.FirstOrDefault(x => x.Key == key) is ClientSelfTestCheck check
            ? check.Outcome is not (SelfTestOutcome.Fail or SelfTestOutcome.Skipped)
            : Passed(run);
    }

    private static SelfTestParts Tested(ClientSelfTestRun run) => run.Parts ?? SelfTestParts.None;

    private async Task ResolveAsync(Client kiosk, string note)
    {
        Result<bool> resolved = await alerts.ResolveAsync(kiosk.CompanyId, AlertKey(kiosk.Id), note);

        if (!resolved.IsSuccess)
        {
            logger.LogWarning("Couldn't clear the self-test alert for client {ClientId}: {Error}", kiosk.Id, resolved.Error);
        }
    }

    private static bool Passed(ClientSelfTestRun run) =>
        run.Status == ClientSelfTestStatus.Completed && !run.Checks.Any(x => x.Outcome == SelfTestOutcome.Fail);

    private ClientSelfTestRun NewRun(Client kiosk, bool isNightly) => new()
    {
        Id = Guid.NewGuid(),
        CompanyId = kiosk.CompanyId,
        ClientId = kiosk.Id,
        RequestedAtUtc = timeProvider.GetUtcNow().UtcDateTime,
        IsNightly = isNightly
    };

    // Never cancelled: a test that ran is always listed.
    private async Task SaveAsync(ClientSelfTestRun run)
    {
        await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

        ctx.ClientSelfTestRuns.Add(run);
        await ctx.SaveChangesAsync();
        fleetEvents.Publish(run.CompanyId);
    }

    private static void AddChecks(ClientSelfTestRun run, IEnumerable<KioskSelfTestCheckDTO> checks)
    {
        int next = run.Checks.Count;

        run.Checks.AddRange(checks.Select((check, index) => new ClientSelfTestCheck
        {
            Id = Guid.NewGuid(),
            RunId = run.Id,
            SortOrder = next + index,
            Key = SelfTestRules.Truncate(check.Key, 50)!,
            // An outcome this server doesn't know is treated as a failure rather than hidden.
            Outcome = System.Enum.IsDefined(check.Outcome) ? check.Outcome : SelfTestOutcome.Fail,
            Code = SelfTestRules.Truncate(check.Code, 50),
            Detail = SelfTestRules.Truncate(check.Detail)
        }));
    }

    /// <summary>Sends the request and fills in the run from the reply, or from why there wasn't one.</summary>
    private async Task AskKioskAsync(string? connectionId, ClientSelfTestRun run, SelfTestParts parts, CancellationToken cancellationToken)
    {
        KioskSelfTestRequestDTO request = new()
        {
            RunId = run.Id,
            FlashDmx = run.FlashRequested,
            Parts = parts,
            ExpectGameMessages = !run.IsNightly
        };

        KioskSelfTestResultDTO? reply;

        using (CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(ReplyTimeout);

            try
            {
                reply = await hubContext.Clients.Client(connectionId!)
                    .InvokeAsync<KioskSelfTestResultDTO>(ClientHubMethods.RunSelfTest, request, timeout.Token);
            }
            catch (Exception ex) when (timeout.EndedKioskCall(ex))
            {
                cancellationToken.ThrowIfCancellationRequested();

                logger.LogWarning("Client {ClientId} did not finish self-test {RunId} in time", run.ClientId, run.Id);
                Finish(run, ClientSelfTestStatus.TimedOut, $"The kiosk didn't reply within {ReplyTimeout.TotalSeconds:0} seconds. It may be frozen; try restarting it.");
                return;
            }
            catch (HubException ex)
            {
                // Raised when the kiosk has no RunSelfTest handler, i.e. a client from before it.
                logger.LogWarning("Client {ClientId} could not run self-test {RunId}: {Error}", run.ClientId, run.Id, ex.Message);
                Finish(run, ClientSelfTestStatus.KioskTooOld, "This kiosk runs an older Lanyard Client without the self-test. Use Restart, then Restart Lanyard client, to update it and try again.");
                return;
            }
        }

        string? problem = ValidateReply(reply, run.Id, expectChecks: (parts & SelfTestPicks.OnKiosk) != SelfTestParts.None);

        if (problem != null)
        {
            logger.LogWarning("Client {ClientId} sent an unusable reply to self-test {RunId}: {Problem}", run.ClientId, run.Id, problem);
            Finish(run, ClientSelfTestStatus.Failed, problem);
            return;
        }

        run.ClientVersion = SelfTestRules.Truncate(reply!.ClientVersion, ClientVersionFormat.MaxLength);
        AddChecks(run, reply.Checks);

        Finish(run, ClientSelfTestStatus.Completed, null);
    }

    /// <summary>
    /// Why a reply can't be stored, or null when it can. The kiosk is trusted only so far: any
    /// holder of the shared kiosk secret can answer for a kiosk ID, so sizes are capped here too.
    /// </summary>
    private static string? ValidateReply(KioskSelfTestResultDTO? reply, Guid runId, bool expectChecks)
    {
        if (reply == null)
        {
            return "The kiosk sent back an empty reply.";
        }

        if (reply.RunId != runId)
        {
            return "The kiosk's reply was for a different self-test.";
        }

        if (reply.Checks == null || (expectChecks && reply.Checks.Count == 0))
        {
            return "The kiosk didn't report any checks.";
        }

        if (reply.Checks.Count > SelfTestRules.MaxChecks)
        {
            return "The kiosk reported more checks than expected.";
        }

        if (reply.Checks.Any(x => string.IsNullOrWhiteSpace(x.Key)))
        {
            return "The kiosk reported a check without a name.";
        }

        return null;
    }

    private void Finish(ClientSelfTestRun run, ClientSelfTestStatus status, string? error)
    {
        run.Status = status;
        run.Error = error;
        run.CompletedAtUtc = timeProvider.GetUtcNow().UtcDateTime;
    }
}
