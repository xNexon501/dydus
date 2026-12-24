namespace Dydus.Sources.WindowsUpdate;

/// <summary>A driver Windows Update has for a device of this PC, whether it is newer than the installed one or not.</summary>
/// <param name="UpdateId">Windows Update's own update ID.</param>
/// <param name="IsHidden">Windows Update leaves it out, because somebody hid it (in DYDUŚ or with another tool).</param>
public sealed record WindowsUpdateDriver(string UpdateId, string Title, bool IsHidden);
