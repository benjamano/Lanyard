using System.Collections.Concurrent;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services;

public class KioskSessionService : IKioskSessionService
{
    public static readonly TimeSpan ConnectionGrace = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan MaxLength = TimeSpan.FromHours(12);

    private const string NoLocation = "This kiosk has no location set. Ask an Admin to set one.";

    private readonly ISystemDbContextFactory _factory;
    private readonly IVideoStreamTokenService _viewerTokens;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<KioskSessionService> _logger;
    private readonly DateTime _serverStartedUtc;

    // Guards _live and everything in LiveSession and KioskPage.
    private readonly Lock _sync = new();
    private readonly Dictionary<KioskScreenKey, LiveSession> _live = [];

    // One sign-in at a time, so two at once can't both think a screen is free.
    private readonly SemaphoreSlim _starting = new(1, 1);

    // Ends that couldn't be written, kept until a sweep manages it. The sign-in itself is over.
    private readonly ConcurrentQueue<EndedSession> _unsavedEnds = new();

    public event Action<KioskScreenKey>? OnChanged;
    public event Action<Guid>? OnSettingsChanged;

    public KioskSessionService(
        ISystemDbContextFactory factory,
        IVideoStreamTokenService viewerTokens,
        ITerminalEventBus clockEvents,
        TimeProvider timeProvider,
        ILogger<KioskSessionService> logger)
    {
        _factory = factory;
        _viewerTokens = viewerTokens;
        _timeProvider = timeProvider;
        _logger = logger;
        _serverStartedUtc = Now;

        // Both are singletons, so this never needs undoing.
        clockEvents.OnClock += OnClock;
    }

    private DateTime Now => _timeProvider.GetUtcNow().UtcDateTime;

    private sealed class LiveSession
    {
        public required KioskSession Session { get; init; }
        public required KioskPage Page { get; init; }
        public required bool HasInput { get; init; }

        // What the person and kiosk looked like when they signed in; any change ends it.
        public required string? SecurityStamp { get; init; }
        public required DateTime? PinSetDate { get; init; }

        public int IdleMinutes { get; set; }
        public DateTime LastUsedUtc { get; set; }

        public DateTime IdleEndsAtUtc => LastUsedUtc.AddMinutes(IdleMinutes);

        public KioskSession Snapshot() => Session with { IdleEndsAtUtc = IdleEndsAtUtc };
    }

    private sealed record EndedSession(KioskSession Session, DateTime EndedAtUtc, KioskSignInEndReason Reason);

    // A person and kiosk as they are in the database now, or why they may not sign in.
    private sealed record Allowed(KioskSignInScreen Screen, int LocationId, string DisplayName, string? SecurityStamp, DateTime? PinSetDate);

    private sealed record Refused(string Message, KioskSignInEndReason Reason);

    public async Task<Result<KioskSignInScreen?>> GetScreenAsync(Guid clientId, int displayIndex, Guid? showId = null, bool isTemporary = false)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            KioskScreenKey key = new(clientId, displayIndex);
            KioskSignInScreen? screen = await LoadScreenAsync(ctx, key, CancellationToken.None);

            if (screen is null && showId is Guid show && await KioskSignInRows.OnlyBehindSignInAsync(ctx, clientId, displayIndex, show, isTemporary))
            {
                screen = new KioskSignInScreen(key, "Kiosk", null, 0, null, KioskSignInMode.HideEverything, false, false, KioskSignInScreen.IdleChoices[0], false,
                    "This show isn't set up on this screen.");
            }

            return Result<KioskSignInScreen?>.Ok(screen);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load sign-in for kiosk {ClientId} screen {DisplayIndex}", clientId, displayIndex);
            return Result<KioskSignInScreen?>.Fail("Couldn't load this screen's sign-in.");
        }
    }

    public KioskPage OpenPage(Guid clientId, int displayIndex, string? viewerToken) =>
        new(new KioskScreenKey(clientId, displayIndex), viewerToken, Now);

    public async Task ClosePageAsync(KioskPage page)
    {
        EndedSession? ended;

        lock (_sync)
        {
            page.Closed = true;
            ended = RemoveIfOn(page, KioskSignInEndReason.ConnectionLost);
        }

        await FinishAsync(ended);
    }

    public void Seen(KioskPage page)
    {
        EndedSession? ended;

        lock (_sync)
        {
            // Before moving LastSeenUtc on, so a page that comes back too late is signed out.
            ended = RemoveIfOver(page.Screen);
            page.LastSeenUtc = Now;
        }

        FinishInBackground(ended);

        // Validating slides its 24 hours on.
        _viewerTokens.ValidateViewerToken(page.Screen.ClientId, page.ViewerToken);
    }

    public bool IsFromKiosk(KioskPage page) => _viewerTokens.ValidateViewerToken(page.Screen.ClientId, page.ViewerToken);

    public KioskSession? Current(KioskPage page) => Read(page, touch: false);

    public KioskSession? Touch(KioskPage page) => Read(page, touch: true);

    private KioskSession? Read(KioskPage page, bool touch)
    {
        EndedSession? ended;
        KioskSession? current = null;

        lock (_sync)
        {
            ended = RemoveIfOver(page.Screen);

            if (_live.TryGetValue(page.Screen, out LiveSession? live) && ReferenceEquals(live.Page, page))
            {
                // Nothing to press means nothing that happens there is somebody using it.
                if (touch && live.HasInput)
                {
                    live.LastUsedUtc = Now;
                }

                current = live.Snapshot();
            }
        }

        FinishInBackground(ended);

        return current;
    }

    public async Task<KioskSession?> CheckAsync(KioskPage page)
    {
        if (Current(page) is not KioskSession session)
        {
            return null;
        }

        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            await RecheckAsync(ctx, session, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Can't tell whether they're still allowed, so not this time.
            _logger.LogError(ex, "Failed to check the sign-in on kiosk {ClientId} screen {DisplayIndex}", page.Screen.ClientId, page.Screen.DisplayIndex);
            return null;
        }

        // The same sign-in, not one that replaced it meanwhile.
        return Current(page) is KioskSession still && still.SignInId == session.SignInId ? still : null;
    }

    public async Task<Result<KioskSession>> StartAsync(KioskPage page, string userId, KioskSignInMethod method)
    {
        KioskScreenKey screen = page.Screen;

        // The address alone isn't proof of being the kiosk.
        if (!IsFromKiosk(page))
        {
            return Result<KioskSession>.Fail("This screen can't be signed in on. Restart the kiosk.");
        }

        await _starting.WaitAsync();

        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            (Allowed? allowed, Refused? refused) = await LoadAllowedAsync(ctx, screen, userId, method, CancellationToken.None);

            if (allowed is null)
            {
                return Result<KioskSession>.Fail(refused!.Message);
            }

            DateTime now = Now;
            List<EndedSession> ended = [];

            lock (_sync)
            {
                // Before anything ends, so a sign-in that can't work doesn't sign them out elsewhere.
                if (GoneProblem(page, method) is string gone)
                {
                    return Result<KioskSession>.Fail(gone);
                }

                if (Remove(screen, KioskSignInEndReason.SomebodyElseSignedIn) is EndedSession here)
                {
                    // The moment the next one starts, so the two are never listed the wrong way round.
                    ended.Add(here with { EndedAtUtc = now, Reason = here.Session.UserId == userId ? KioskSignInEndReason.SignedOut : here.Reason });
                }

                foreach (KioskScreenKey other in _live.Where(x => x.Value.Session.UserId == userId).Select(x => x.Key).ToList())
                {
                    ended.Add(Remove(other, KioskSignInEndReason.SignedInOnAnotherKiosk)!);
                }
            }

            foreach (EndedSession one in ended)
            {
                await FinishAsync(one);
            }

            KioskSession session = new(Guid.NewGuid(), screen, allowed.Screen.CompanyId, allowed.LocationId, userId,
                allowed.DisplayName, method, now, now.AddMinutes(allowed.Screen.IdleMinutes));

            // Before SaveStartAsync closes what's left, so each keeps its own end time and reason.
            await SaveUnsavedEndsAsync(CancellationToken.None);
            await SaveStartAsync(ctx, session);

            lock (_sync)
            {
                // Again, as it may have gone while that was saved.
                if (GoneProblem(page, method) is string gone)
                {
                    _unsavedEnds.Enqueue(new EndedSession(session, Now, KioskSignInEndReason.ConnectionLost));

                    return Result<KioskSession>.Fail(gone);
                }

                page.LastSeenUtc = Now;
                _live[screen] = new LiveSession
                {
                    Session = session,
                    Page = page,
                    HasInput = allowed.Screen.HasInput,
                    SecurityStamp = allowed.SecurityStamp,
                    PinSetDate = allowed.PinSetDate,
                    IdleMinutes = allowed.Screen.IdleMinutes,
                    LastUsedUtc = now
                };
            }

            _logger.LogInformation("Kiosk sign-in: {UserId} on kiosk {ClientId} screen {DisplayIndex} with {Method}", userId, screen.ClientId, screen.DisplayIndex, method);
            RaiseChanged(screen);

            return Result<KioskSession>.Ok(session);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to sign in on kiosk {ClientId} screen {DisplayIndex}", screen.ClientId, screen.DisplayIndex);
            return Result<KioskSession>.Fail("Couldn't sign you in. Try again.");
        }
        finally
        {
            _starting.Release();
        }
    }

    // A phone can scan a code on a screen that has since lost its connection. Nothing would show there,
    // and the sign-in would only last until it's next looked at.
    private string? GoneProblem(KioskPage page, KioskSignInMethod method) =>
        page.Closed ? "This screen has closed."
        : method == KioskSignInMethod.Qr && Now - page.LastSeenUtc > ConnectionGrace ? "The kiosk has lost its connection. Try again when it's back."
        : null;

    public async Task SignOutAsync(KioskPage page)
    {
        EndedSession? ended;

        lock (_sync)
        {
            ended = RemoveIfOn(page, KioskSignInEndReason.SignedOut);
        }

        await FinishAsync(ended);
    }

    public KioskSession? OfPerson(string userId) => ReadPerson(userId, null);

    public KioskSession? KeepPersonSignedIn(string userId, Guid signInId)
    {
        KioskSession? session = ReadPerson(userId, signInId);

        if (session is not null)
        {
            RaiseChanged(session.Screen);
        }

        return session;
    }

    // With a sign-in to keep, counts as using it.
    private KioskSession? ReadPerson(string userId, Guid? keep)
    {
        EndedSession? ended = null;
        KioskSession? current = null;

        lock (_sync)
        {
            if (_live.Values.FirstOrDefault(x => x.Session.UserId == userId) is LiveSession live)
            {
                ended = RemoveIfOver(live.Session.Screen);

                if (ended is null && (keep is null || live.Session.SignInId == keep))
                {
                    live.LastUsedUtc = keep is null ? live.LastUsedUtc : Now;
                    current = live.Snapshot();
                }
            }
        }

        FinishInBackground(ended);

        return current;
    }

    public async Task SignOutPersonAsync(string userId, Guid signInId)
    {
        EndedSession? ended = null;

        lock (_sync)
        {
            if (_live.Values.FirstOrDefault(x => x.Session.UserId == userId && x.Session.SignInId == signInId) is LiveSession live)
            {
                ended = Remove(live.Session.Screen, KioskSignInEndReason.SignedOut);
            }
        }

        await FinishAsync(ended);
    }

    public IReadOnlyList<KioskSession> OnKiosk(Guid clientId)
    {
        lock (_sync)
        {
            return [.. _live.Values.Select(x => x.Snapshot()).Where(x => x.Screen.ClientId == clientId).OrderBy(x => x.Screen.DisplayIndex)];
        }
    }

    public async Task SignOutByAdminAsync(Guid clientId, Guid signInId)
    {
        EndedSession? ended = null;

        lock (_sync)
        {
            if (_live.Values.FirstOrDefault(x => x.Session.SignInId == signInId && x.Session.Screen.ClientId == clientId) is LiveSession live)
            {
                ended = Remove(live.Session.Screen, KioskSignInEndReason.SignedOutByAdmin);
            }
        }

        await FinishAsync(ended);
    }

    public async Task SettingsChangedAsync(Guid clientId)
    {
        List<KioskSession> sessions;

        lock (_sync)
        {
            sessions = [.. _live.Values.Where(x => x.Session.Screen.ClientId == clientId).Select(x => x.Snapshot())];
        }

        try
        {
            if (sessions.Count > 0)
            {
                await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

                foreach (KioskSession session in sessions)
                {
                    await RecheckAsync(ctx, session, CancellationToken.None);
                }
            }
        }
        catch (Exception ex)
        {
            // The half-minute recheck gets to it.
            _logger.LogError(ex, "Failed to check the sign-ins on kiosk {ClientId} after its settings changed", clientId);
        }

        Raise(OnSettingsChanged, clientId, clientId);
    }

    public async Task SweepAsync(bool recheck, CancellationToken cancellationToken = default)
    {
        List<EndedSession> ended = [];
        List<KioskSession> remaining;

        lock (_sync)
        {
            foreach (KioskScreenKey screen in _live.Keys.ToList())
            {
                if (RemoveIfOver(screen) is EndedSession over)
                {
                    ended.Add(over);
                }
            }

            remaining = [.. _live.Values.Select(x => x.Snapshot())];
        }

        foreach (EndedSession one in ended)
        {
            await FinishAsync(one);
        }

        if (!recheck)
        {
            return;
        }

        await SaveUnsavedEndsAsync(cancellationToken);

        if (remaining.Count == 0)
        {
            return;
        }

        await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync(cancellationToken);

        foreach (KioskSession session in remaining)
        {
            await RecheckAsync(ctx, session, cancellationToken);
        }
    }

    public async Task CloseLeftOpenAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // A minute's grace, so one being written this moment isn't taken for left open.
            DateTime started = Now.AddMinutes(-1) > _serverStartedUtc ? Now.AddMinutes(-1) : _serverStartedUtc;

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync(cancellationToken);

            List<KioskSignIn> open = await ctx.KioskSignIns
                .TagWith("Kiosk sign-ins still open in the records, to close those nobody is signed in for")
                .TagWithCallSite()
                .Where(x => x.EndedAtUtc == null && x.StartedAtUtc < started)
                .ToListAsync(cancellationToken);

            HashSet<Guid> live;

            lock (_sync)
            {
                live = [.. _live.Values.Select(x => x.Session.SignInId)];
            }

            // Ends waiting to be saved know better when and why.
            live.UnionWith(_unsavedEnds.Select(x => x.Session.SignInId));
            open.RemoveAll(x => live.Contains(x.Id));

            foreach (KioskSignIn row in open)
            {
                Close([row], row.StartedAtUtc > _serverStartedUtc ? row.StartedAtUtc : _serverStartedUtc, KioskSignInEndReason.ServerRestarted);
            }

            await ctx.SaveChangesAsync(cancellationToken);

            if (open.Count > 0)
            {
                _logger.LogInformation("Closed {Count} kiosk sign-in records left open by another server run", open.Count);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to close the kiosk sign-ins left open by another server run");
        }
    }

    private void OnClock(TerminalClockEvent clocked)
    {
        if (clocked.Direction != ClockDirection.Out || clocked.UserId is not string userId)
        {
            return;
        }

        List<EndedSession> ended = [];

        lock (_sync)
        {
            foreach (KioskScreenKey screen in _live.Where(x => x.Value.Session.UserId == userId).Select(x => x.Key).ToList())
            {
                ended.Add(Remove(screen, KioskSignInEndReason.ClockedOut)!);
            }
        }

        foreach (EndedSession one in ended)
        {
            FinishInBackground(one);
        }
    }

    // --- Ending. The memory side always goes first, so a database problem can't keep anybody signed in. ---

    // Each of these is called with _sync held.
    private EndedSession? Remove(KioskScreenKey screen, KioskSignInEndReason reason) =>
        _live.Remove(screen, out LiveSession? live) ? new EndedSession(live.Snapshot(), Now, reason) : null;

    private EndedSession? RemoveIfOn(KioskPage page, KioskSignInEndReason reason) =>
        _live.TryGetValue(page.Screen, out LiveSession? live) && ReferenceEquals(live.Page, page) ? Remove(page.Screen, reason) : null;

    private EndedSession? RemoveIfOver(KioskScreenKey screen)
    {
        if (!_live.TryGetValue(screen, out LiveSession? live))
        {
            return null;
        }

        DateTime now = Now;
        KioskSignInEndReason? reason =
            now >= live.IdleEndsAtUtc ? KioskSignInEndReason.NotUsed
            : now - live.Page.LastSeenUtc > ConnectionGrace ? KioskSignInEndReason.ConnectionLost
            : now - live.Session.StartedAtUtc >= MaxLength ? KioskSignInEndReason.TimeLimit
            : null;

        return reason is KioskSignInEndReason over ? Remove(screen, over) : null;
    }

    private void FinishInBackground(EndedSession? ended)
    {
        if (ended is not null)
        {
            // FinishAsync catches everything itself.
            _ = Task.Run(() => FinishAsync(ended));
        }
    }

    private async Task FinishAsync(EndedSession? ended)
    {
        if (ended is null)
        {
            return;
        }

        _logger.LogInformation("Kiosk sign-in ended: {UserId} on kiosk {ClientId} screen {DisplayIndex}, {Reason}",
            ended.Session.UserId, ended.Session.Screen.ClientId, ended.Session.Screen.DisplayIndex, ended.Reason);

        RaiseChanged(ended.Session.Screen);

        if (!await SaveEndAsync(ended, CancellationToken.None))
        {
            _unsavedEnds.Enqueue(ended);
        }
    }

    private void RaiseChanged(KioskScreenKey screen) => Raise(OnChanged, screen, screen.ClientId);

    private void Raise<T>(Action<T>? handlers, T what, Guid clientId)
    {
        foreach (Action<T> handler in handlers?.GetInvocationList().Cast<Action<T>>() ?? [])
        {
            try
            {
                handler(what);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "A kiosk page failed to follow a sign-in change on kiosk {ClientId}", clientId);
            }
        }
    }

    private async Task SaveUnsavedEndsAsync(CancellationToken cancellationToken)
    {
        for (int left = _unsavedEnds.Count; left > 0 && _unsavedEnds.TryDequeue(out EndedSession? ended); left--)
        {
            if (!await SaveEndAsync(ended, cancellationToken))
            {
                _unsavedEnds.Enqueue(ended);
                return;
            }
        }
    }

    private async Task<bool> SaveEndAsync(EndedSession ended, CancellationToken cancellationToken)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync(cancellationToken);

            // Gone when the person was erased or the kiosk deleted; already closed when the next
            // sign-in on the screen got there first.
            KioskSignIn? row = await ctx.KioskSignIns
                .TagWith("One kiosk sign-in still open, to record when and why it ended")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == ended.Session.SignInId && x.EndedAtUtc == null, cancellationToken);

            if (row is not null)
            {
                Close([row], ended.EndedAtUtc, ended.Reason);
                await ctx.SaveChangesAsync(cancellationToken);
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to record the end of kiosk sign-in {SignInId}; it will be tried again", ended.Session.SignInId);
            return false;
        }
    }

    private static void Close(IEnumerable<KioskSignIn> rows, DateTime endedAtUtc, KioskSignInEndReason reason)
    {
        foreach (KioskSignIn row in rows)
        {
            row.EndedAtUtc = endedAtUtc;
            row.EndReason = reason;
        }
    }

    private async Task SaveStartAsync(ApplicationDbContext ctx, KioskSession session)
    {
        // An end that couldn't be written yet would hold the screen's one open place.
        List<KioskSignIn> open = await ctx.KioskSignIns
            .TagWith("Kiosk sign-ins still open on this screen, to close before a new one")
            .TagWithCallSite()
            .Where(x => x.ClientId == session.Screen.ClientId && x.DisplayIndex == session.Screen.DisplayIndex && x.EndedAtUtc == null)
            .ToListAsync();

        if (open.Count > 0)
        {
            Close(open, session.StartedAtUtc, KioskSignInEndReason.SomebodyElseSignedIn);
            await ctx.SaveChangesAsync();
        }

        ctx.KioskSignIns.Add(new KioskSignIn
        {
            Id = session.SignInId,
            CompanyId = session.CompanyId,
            ClientId = session.Screen.ClientId,
            DisplayIndex = session.Screen.DisplayIndex,
            UserId = session.UserId,
            Method = session.Method,
            StartedAtUtc = session.StartedAtUtc
        });

        await ctx.SaveChangesAsync();
    }

    // --- Who may be signed in where. ---

    private async Task RecheckAsync(ApplicationDbContext ctx, KioskSession session, CancellationToken cancellationToken)
    {
        (Allowed? allowed, Refused? refused) = await LoadAllowedAsync(ctx, session.Screen, session.UserId, session.Method, cancellationToken);
        EndedSession? ended = null;
        bool timeChanged = false;

        lock (_sync)
        {
            if (!_live.TryGetValue(session.Screen, out LiveSession? live) || live.Session.SignInId != session.SignInId)
            {
                return;
            }

            KioskSignInEndReason? reason =
                allowed is null ? refused!.Reason
                : allowed.LocationId != session.LocationId || allowed.Screen.CompanyId != session.CompanyId || allowed.Screen.HasInput != live.HasInput ? KioskSignInEndReason.KioskChanged
                : allowed.SecurityStamp != live.SecurityStamp ? KioskSignInEndReason.AccountChanged
                : session.Method == KioskSignInMethod.Pin && allowed.PinSetDate != live.PinSetDate ? KioskSignInEndReason.AccountChanged
                : null;

            if (reason is KioskSignInEndReason why)
            {
                ended = Remove(session.Screen, why);
            }
            else
            {
                timeChanged = live.IdleMinutes != allowed!.Screen.IdleMinutes;
                live.IdleMinutes = allowed.Screen.IdleMinutes;
            }
        }

        await FinishAsync(ended);

        // Their phone says when it runs out.
        if (timeChanged)
        {
            RaiseChanged(session.Screen);
        }
    }

    private async Task<(Allowed? Allowed, Refused? Refused)> LoadAllowedAsync(
        ApplicationDbContext ctx, KioskScreenKey key, string userId, KioskSignInMethod method, CancellationToken cancellationToken)
    {
        KioskSignInScreen? screen = await LoadScreenAsync(ctx, key, cancellationToken);

        if (screen is null)
        {
            return (null, new Refused("Sign-in is switched off on this screen.", KioskSignInEndReason.KioskChanged));
        }

        // Without a touchscreen or mouse there is nowhere to type a PIN.
        if (method == KioskSignInMethod.Pin ? !screen.WithPin || !screen.HasInput : !screen.WithQr)
        {
            return (null, new Refused(method == KioskSignInMethod.Pin
                ? "This screen doesn't take PINs."
                : "This screen doesn't take QR codes.", KioskSignInEndReason.KioskChanged));
        }

        if (screen.Problem is not null || screen.LocationId is not int locationId)
        {
            return (null, new Refused(screen.Problem ?? NoLocation, KioskSignInEndReason.KioskChanged));
        }

        DateTimeOffset now = new(Now, TimeSpan.Zero);

        UserProfile? user = await ctx.UserLocationMemberships
            .AsNoTracking()
            .TagWith("Somebody signing in on a kiosk, if they work at its location and aren't locked out")
            .TagWithCallSite()
            .Where(x => x.UserId == userId && x.LocationId == locationId
                && x.Location!.CompanyId == screen.CompanyId
                && (x.User!.LockoutEnd == null || x.User.LockoutEnd < now))
            .Select(x => x.User)
            .FirstOrDefaultAsync(cancellationToken);

        if (user is null || user.Id == ApplicationDbContext.SystemDeletedUserPlaceholderId)
        {
            return (null, new Refused("You don't work at this location.", KioskSignInEndReason.AccountChanged));
        }

        DateTime? pinSetDate = await ctx.UserClockInPins
            .AsNoTracking()
            .TagWith("When the person's clock-in PIN was set, to notice it changing while they are signed in on a kiosk")
            .TagWithCallSite()
            .Where(x => x.UserId == userId)
            .Select(x => (DateTime?)x.SetDate)
            .FirstOrDefaultAsync(cancellationToken);

        return (new Allowed(screen, locationId, RotaNames.Public(user), user.SecurityStamp, pinSetDate), null);
    }

    private static async Task<KioskSignInScreen?> LoadScreenAsync(ApplicationDbContext ctx, KioskScreenKey key, CancellationToken cancellationToken)
    {
        List<ClientProjectionSettings> rows = await ctx.ClientProjectionSettings
            .AsNoTracking()
            .TagWith("One kiosk screen that asks for sign-in, with its kiosk's sign-in settings")
            .TagWithCallSite()
            .Include(x => x.Client)
            .Where(x => x.ClientId == key.ClientId && x.DisplayIndex == key.DisplayIndex
                && x.IsActive && x.SignInMode != KioskSignInMode.Off && x.Client!.SignInEnabled)
            .ToListAsync(cancellationToken);

        if (rows.Count == 0)
        {
            return null;
        }

        Client kiosk = rows[0].Client!;

        // A kiosk still on the old shared secret has no credential of its own, so nothing to revoke.
        List<bool> credentials = await ctx.ClientCredentials
            .AsNoTracking()
            .TagWith("Whether a kiosk that asks for sign-in has been unpaired")
            .TagWithCallSite()
            .Where(x => x.ClientId == key.ClientId)
            .Select(x => x.IsActive)
            .Distinct()
            .ToListAsync(cancellationToken);

        string? location = await ctx.Locations
            .AsNoTracking()
            .TagWith("Name of the location of a kiosk that asks for sign-in, if it and its company are still active")
            .TagWithCallSite()
            .Where(x => x.Id == kiosk.LocationId && x.CompanyId == kiosk.CompanyId && x.IsActive && x.Company!.IsActive)
            .Select(x => x.Name)
            .FirstOrDefaultAsync(cancellationToken);

        string? problem =
            credentials.Count > 0 && !credentials.Contains(true) ? "This kiosk isn't paired any more."
            : kiosk.LocationId is null ? NoLocation
            : location is null ? "This kiosk's location is closed."
            : null;

        // A screen has one row; if it ever had two, the stricter answer is the safe one.
        return new KioskSignInScreen(
            key,
            kiosk.Name,
            location,
            kiosk.CompanyId,
            kiosk.LocationId,
            rows.Min(x => x.SignInMode),
            kiosk.SignInWithPin,
            kiosk.SignInWithQr,
            Math.Clamp(kiosk.SignInIdleMinutes, 1, 30),
            rows.All(x => x.HasInput),
            problem);
    }
}
