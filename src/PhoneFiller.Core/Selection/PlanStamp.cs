using PhoneFiller.Core.Device;

namespace PhoneFiller.Core.Selection;

/// <summary>
/// What a preview was built from. A plan may only be started while all of it still holds: the same phone, the same
/// target and protected folders, the same Replace/Add choice, and a preview that actually read the phone (so it knows
/// what is already there, how much space is free, and which paths it must not overwrite).
/// </summary>
public sealed class PlanStamp
{
    public string? HardwareId { get; }
    public string? TargetRoot { get; }
    public IReadOnlyList<string> ProtectedFolders { get; }
    public TargetMode Mode { get; }
    public bool PhoneIndexed { get; }

    public PlanStamp(string? hardwareId, string? targetRoot, IEnumerable<string>? protectedFolders, TargetMode mode, bool phoneIndexed)
    {
        HardwareId = hardwareId;
        TargetRoot = string.IsNullOrWhiteSpace(targetRoot) ? null : RemotePath.Normalize(targetRoot);
        ProtectedFolders = (protectedFolders ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Select(RemotePath.Normalize)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        Mode = mode;
        PhoneIndexed = phoneIndexed;
    }

    /// <summary>Why a plan with this stamp can't be started in the situation <paramref name="now"/>; null if it can.</summary>
    public string? CannotStartReason(PlanStamp now)
    {
        if (!PhoneIndexed || HardwareId == null)
            return "This preview was made without the phone, so it doesn't know what is already on it or how much space is free. " +
                   "Click Preview again now that the phone is connected.";
        if (now.HardwareId == null) return "Connect the phone first.";
        if (!string.Equals(HardwareId, now.HardwareId, StringComparison.Ordinal))
            return "A different phone is connected than the one this preview was made for. Click Preview again.";
        if (!string.Equals(TargetRoot, now.TargetRoot, StringComparison.OrdinalIgnoreCase))
            return "The target folder changed since the preview. Click Preview again.";
        if (!ProtectedFolders.SequenceEqual(now.ProtectedFolders, StringComparer.OrdinalIgnoreCase))
            return "The protected folders changed since the preview. Click Preview again.";
        if (Mode != now.Mode)
            return "Replace/Add changed since the preview. Click Preview again.";
        return null;
    }
}
