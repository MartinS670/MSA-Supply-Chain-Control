using Unity.Entities;

namespace MSA.StockTools;

internal struct StockDestinationPicker
{
    private Entity lastSelection;
    internal bool Active { get; private set; }

    internal void Start(Entity selection)
    {
        lastSelection = selection;
        Active = true;
    }

    internal bool Observe(Entity selection)
    {
        if (!Active || selection == lastSelection)
            return false;
        lastSelection = selection;
        return selection != Entity.Null;
    }

    internal void Stop() => this = default;
}
