using NetworkManager.Core.Maintenance;

namespace NetworkManager;

// Keep the saved revision that the user actually edited until an explicit reload or save.
internal sealed class BypassDraft
{
    public BypassView? Saved { get; private set; }
    public List<PrivateGroup> Groups { get; } = [];
    public bool Dirty { get; set; }
    public bool Conflict { get; private set; }

    public bool Accept(BypassView disk, bool pendingInput, bool replace)
    {
        if (!replace && (Dirty || pendingInput))
        {
            Conflict = Saved?.Revision != disk.Revision;
            return false;
        }
        Saved = disk;
        Groups.Clear();
        Groups.AddRange(disk.Groups);
        Dirty = Conflict = false;
        return true;
    }

    public void ReadFailed() => Conflict = true;
}
