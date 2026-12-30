namespace Lanyard.Application.Services.Projection.Shows;

/// <summary>
/// Which screen's cues count when one show is on several. Screens showing the same show aren't in
/// step, so for each kiosk a show drives, the first screen to reach it leads and the others' cues
/// are left out until it finishes, pauses or moves to another show.
/// </summary>
public sealed class SceneCueLeads
{
    private readonly Dictionary<(Guid ScreenKiosk, int Display), Guid> _runs = [];
    private readonly Dictionary<(Guid ShowId, Guid TargetKiosk), Guid> _leads = [];
    private readonly Lock _lock = new();

    /// <summary>
    /// A run has started on a screen. It replaces the run that was there, whose loop may not have
    /// finished yet, so a restarted show doesn't lose its first cues to its old self.
    /// </summary>
    public void Start(Guid runId, Guid screenKiosk, int display)
    {
        lock (_lock)
        {
            if (_runs.TryGetValue((screenKiosk, display), out Guid replaced) && replaced != runId)
            {
                DropLeads(replaced);
            }

            _runs[(screenKiosk, display)] = runId;
        }
    }

    /// <returns>True when this run leads (or now does), so its cue fires. Never for a run that has ended.</returns>
    public bool TryLead(Guid showId, Guid targetKiosk, Guid runId)
    {
        lock (_lock)
        {
            return _runs.ContainsValue(runId)
                && (_leads.TryAdd((showId, targetKiosk), runId) || _leads[(showId, targetKiosk)] == runId);
        }
    }

    /// <summary>The run has paused or moved to another show: the next screen to reach a cue takes over.</summary>
    public void Yield(Guid runId)
    {
        lock (_lock)
        {
            DropLeads(runId);
        }
    }

    /// <summary>The run has ended. A cue of its that is still being looked up can't take the lead after this.</summary>
    public void End(Guid runId)
    {
        lock (_lock)
        {
            DropLeads(runId);

            foreach ((Guid, int) screen in _runs.Where(x => x.Value == runId).Select(x => x.Key).ToList())
            {
                _runs.Remove(screen);
            }
        }
    }

    private void DropLeads(Guid runId)
    {
        foreach ((Guid, Guid) key in _leads.Where(x => x.Value == runId).Select(x => x.Key).ToList())
        {
            _leads.Remove(key);
        }
    }
}
