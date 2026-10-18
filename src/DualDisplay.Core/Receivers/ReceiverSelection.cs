namespace DualDisplay.Core.Receivers;

/// <summary>Tracks which receivers the user picked. Mirroring targets at most <see cref="MaxReceivers"/> at once.</summary>
public sealed class ReceiverSelection
{
    public const int MaxReceivers = 2;

    private readonly List<Receiver> _selected = [];

    public IReadOnlyList<Receiver> Selected => _selected;

    public bool IsFull => _selected.Count >= MaxReceivers;

    public bool IsSelected(Receiver receiver) => _selected.Any(r => r.Id == receiver.Id);

    /// <summary>Adds the receiver. Returns false when two are already selected.</summary>
    public bool TrySelect(Receiver receiver)
    {
        if (IsSelected(receiver)) return true;
        if (IsFull) return false;
        _selected.Add(receiver);
        return true;
    }

    public void Deselect(Receiver receiver) => _selected.RemoveAll(r => r.Id == receiver.Id);

    public void Clear() => _selected.Clear();
}
