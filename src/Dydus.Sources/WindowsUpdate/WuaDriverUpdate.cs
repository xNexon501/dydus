namespace Dydus.Sources.WindowsUpdate;

/// <summary>A driver update as Windows Update Agent describes it, copied out of the COM objects.</summary>
internal sealed record WuaDriverUpdate
{
    /// <summary>Windows Update's own update ID. Not the Microsoft Update Catalog ID of the same package.</summary>
    public required string UpdateId { get; init; }

    public required string Title { get; init; }

    /// <summary>Hardware or compatible IDs this update is installable on, one per matching device.</summary>
    public required IReadOnlyList<string> HardwareIds { get; init; }

    public DateOnly? Date { get; init; }

    public string? Provider { get; init; }

    public string? Manufacturer { get; init; }

    public string? Class { get; init; }

    /// <summary>Somebody hid it, so Windows Update does not install it by itself.</summary>
    public bool IsHidden { get; init; }

    /// <summary>Update IDs of the older drivers this one takes the place of.</summary>
    public IReadOnlyList<string> Replaces { get; init; } = [];
}
