namespace Lanyard.Application.Services.Projection.Shows;

/// <summary>
/// Which screen's cues count when one show is on several. Screens showing the same show aren't in
/// step, so for each kiosk a show drives, the first screen to reach it leads and the others' cues
/// are left out until it finishes.
/// </summary>
public sealed class SceneCueLeads
{
    private readonly Dictionary<(Guid ShowId, Guid TargetKiosk), Guid> _leads = [];
    private readonly Lock _lock = new();

    /// <returns>True when this run leads (or now does), so its cue fires.</returns>
    public bool TryLead(Guid showId, Guid targetKiosk, Guid runId)
    {
        lock (_lock)
        {
            return _leads.TryAdd((showId, targetKiosk), runId) || _leads[(showId, targetKiosk)] == runId;
        }
    }

    /// <summary>The run has ended, or moved to another show: the next screen to reach a cue takes over.</summary>
    public void Release(Guid runId)
    {
        lock (_lock)
        {
            foreach ((Guid, Guid) key in _leads.Where(x => x.Value == runId).Select(x => x.Key).ToList())
            {
                _leads.Remove(key);
            }
        }
    }
}
