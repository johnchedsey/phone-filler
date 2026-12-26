using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhoneFiller.App.Views;
using PhoneFiller.Core;
using PhoneFiller.Core.Device;
using PhoneFiller.Core.Transfer;

namespace PhoneFiller.App.ViewModels;

/// <summary>Rename, move and delete inside the target folder, also in folders unlocked inside a protected one. The rules live in <see cref="PhoneFileManager"/>.</summary>
public partial class DeviceViewModel
{
    /// <summary>Every highlighted row (<see cref="SelectedEntry"/> is only the first).</summary>
    private IReadOnlyList<FolderEntry> _selection = [];

    [ObservableProperty] private bool _isManaging;

    partial void OnIsManagingChanged(bool value) => ManageStateChanged();

    public void SetSelection(IReadOnlyList<FolderEntry> selection)
    {
        _selection = selection;
        ManageStateChanged();
    }

    public void ManageStateChanged()
    {
        OnPropertyChanged(nameof(CanManage));
        OnPropertyChanged(nameof(CanRename));
        OnPropertyChanged(nameof(CanSetFolder));
        OnPropertyChanged(nameof(ManageHint));
        OnPropertyChanged(nameof(UnlockButtonText));
        OnPropertyChanged(nameof(UnlockToolTip));
        ToggleUnlockCommand.NotifyCanExecuteChanged();
        RenameEntryCommand.NotifyCanExecuteChanged();
        MoveEntriesCommand.NotifyCanExecuteChanged();
        DeleteEntriesCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Why the highlighted rows can't be changed now, or null if they can.</summary>
    private string? ManageBlockedReason =>
        Serial == null || main.HardwareId is not { } hw ? "Connect a phone first."
        : IsManaging ? "Working…"
        : main.Transfer.IsRunning || main.Transfer.IsPreparingSend || DeviceLease.IsHeld(AppPaths.LocksDir, hw)
            ? "A transfer is running. Files can be changed when it has finished."
        : _selection.Count == 0 ? "Select rows inside the target folder to rename, move or delete them (Ctrl or Shift for several)."
        : _selection.Select(e => PhoneFileManager.BlockedReason(e.FullPath, main.TargetFolder, main.ProtectedFolders, main.UnlockedFolders)).FirstOrDefault(r => r != null)
          is { } why ? why + (!WillLock && CanToggleUnlock ? " Unlock it to change it." : "") : null;

    public bool CanManage => ManageBlockedReason == null;
    public bool CanRename => CanManage && _selection.Count == 1;
    /// <summary>The TARGET and PROTECTED buttons act on one folder.</summary>
    public bool CanSetFolder => _selection.Count <= 1 && !IsManaging;

    public string ManageHint => ManageBlockedReason ?? (_selection.Count == 1 ? $"Selected: {_selection[0].Name}" : $"{_selection.Count:N0} selected");

    private sealed record ManageContext(PhoneFileManager Manager, string Serial, string HardwareId, string Target, IReadOnlyList<RemoteEntry> Entries)
    {
        public List<string> Paths => Entries.Select(e => e.FullPath).ToList();
    }

    /// <summary>Fixes the phone, target and rows before any prompt, so a phone change while it is open can't redirect the work.</summary>
    private ManageContext? Capture()
    {
        if (!CanManage || Serial is not { } serial || main.HardwareId is not { } hw || main.TargetFolder is not { } target) return null;
        var manager = new PhoneFileManager(main.ManualDeviceFor(hw), serial, hw, target, () => main.ProtectedFor(hw), AppPaths.LocksDir,
            () => main.UnlockedFor(hw));
        return new ManageContext(manager, serial, hw, target, _selection.Select(e => e.Entry).ToList());
    }

    [RelayCommand(CanExecute = nameof(CanRename))]
    private async Task RenameEntryAsync()
    {
        if (Capture() is not { Entries: [var entry] } c) return;
        var dialog = new RenameWindow(entry.Name, entry.IsDirectory) { Owner = Application.Current.MainWindow };
        if (dialog.ShowDialog() != true || dialog.NewName == entry.Name) return;
        await RunManageAsync(c, "Rename", "Renamed", $" -> {dialog.NewName}", _ => c.Manager.RenameAsync(entry.FullPath, dialog.NewName),
            (unlocked, done) => done.Count == 0 ? [.. unlocked ?? []] : ProtectedPaths.UnlockedAfterRename(unlocked, entry.FullPath,
                RemotePath.Combine(RemotePath.Parent(entry.FullPath), RemotePath.Compose(dialog.NewName))));
    }

    [RelayCommand(CanExecute = nameof(CanManage))]
    private async Task MoveEntriesAsync()
    {
        if (Capture() is not { } c) return;
        var dialog = new MoveToWindow(main.DeviceFor(c.HardwareId), c.Serial, c.Target, main.ProtectedFor(c.HardwareId),
                main.UnlockedFor(c.HardwareId), c.Paths, CurrentPath)
            { Owner = Application.Current.MainWindow };
        if (dialog.ShowDialog() != true) return;
        var losing = PhoneFileManager.LosingProtection(c.Paths, dialog.Destination, main.ProtectedFor(c.HardwareId));
        if (losing.Count > 0 && MessageBox.Show(
                $"This moves {(losing.Count == 1 ? $"\"{RemotePath.FileName(losing[0])}\"" : $"{losing.Count:N0} items")} out of a protected folder, to\n\n{dialog.Destination}\n\n" +
                "That folder isn't protected, so the next Replace run will DELETE what you move there.\n\nMove anyway?",
                "Move out of a protected folder", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            BrowseStatus = "Nothing was moved.";
            return;
        }
        await RunManageAsync(c, "Move", "Moved", $" -> {dialog.Destination}", p => c.Manager.MoveAsync(c.Paths, dialog.Destination, p),
            ProtectedPaths.UnlockedAfterRemoval);
    }

    [RelayCommand(CanExecute = nameof(CanManage))]
    private async Task DeleteEntriesAsync()
    {
        if (Capture() is not { } c) return;
        ManagedContents contents;
        IsManaging = true;
        BrowseStatus = "Counting files…";
        try { contents = await c.Manager.MeasureAsync(c.Entries); }
        catch (Exception ex)
        {
            BrowseStatus = "Nothing was deleted.";
            MessageBox.Show("Couldn't count the files, so nothing was deleted.\n\n" + ex.Message, "Delete from phone");
            return;
        }
        finally { IsManaging = false; }

        var what = string.Join(" and ", new[] { Plural(contents.Folders, "folder"), Plural(contents.LooseFiles, "file") }.Where(s => s.Length > 0));
        var inside = contents.Folders > 0 ? $"{contents.TotalFiles:N0} file{(contents.TotalFiles == 1 ? "" : "s")} in total, " : "";
        var names = string.Join("\n", c.Entries.Take(10).Select(e => "    " + e.Name));
        if (c.Entries.Count > 10) names += $"\n    … and {c.Entries.Count - 10:N0} more";
        var kept = c.Paths.Any(p => ProtectedPaths.IsProtected(p, main.ProtectedFor(c.HardwareId)))
            ? "🔓 This is music from a protected folder that you unlocked.\n\n" : "";
        if (MessageBox.Show($"Permanently delete {what} from the phone ({inside}{Fmt.Bytes(contents.Bytes)})?\n\n{names}\n\n{kept}This can't be undone.",
                "Delete from phone", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            BrowseStatus = "Nothing was deleted.";
            return;
        }
        await RunManageAsync(c, "Delete", "Deleted", "", p => c.Manager.DeleteAsync(c.Paths, p),
            ProtectedPaths.UnlockedAfterRemoval);
    }

    private static string Plural(int n, string noun) => n == 0 ? "" : $"{n:N0} {noun}{(n == 1 ? "" : "s")}";

    /// <param name="unlockedAfter">The phone's unlocked folders after the items in the second argument were changed.</param>
    private async Task RunManageAsync(ManageContext c, string title, string verb, string logDetail, Func<IProgress<int>, Task<ManageResult>> work,
        Func<IEnumerable<string>?, IReadOnlyCollection<string>, IReadOnlyList<string>> unlockedAfter)
    {
        if (IsManaging) return;
        string status;
        string? problem = null;
        IsManaging = true;
        try
        {
            BrowseStatus = title + "…";
            var progress = new Progress<int>(n => { if (IsManaging) BrowseStatus = $"{title}: {n:N0} of {c.Entries.Count:N0}"; });
            var r = await work(progress);
            status = $"{verb} {r.Done.Count:N0} of {c.Entries.Count:N0}.";
            main.SetUnlocked(c.HardwareId, [.. unlockedAfter(main.UnlockedFor(c.HardwareId), r.Done)]);
            AppLog.Write($"[phone files] {verb}: {string.Join(" | ", r.Done)}{logDetail}" +
                         string.Concat(r.Failed.Select(f => $"\n  failed: {f.Path}: {f.Reason}")) +
                         (r.NotTried.Count > 0 ? $"\n  not tried: {string.Join(" | ", r.NotTried)}" : ""));
            if (!r.Ok)
            {
                problem = status + "\n\n" + string.Join("\n\n", r.Failed.Take(8).Select(f => $"{RemotePath.FileName(f.Path)}: {f.Reason}"));
                if (r.Failed.Count > 8) problem += $"\n\n… and {r.Failed.Count - 8:N0} more (see the log).";
                if (r.NotTried.Count > 0) problem += $"\n\nThe phone stopped answering, so {r.NotTried.Count:N0} more weren't touched.";
            }
        }
        catch (Exception ex)
        {
            status = $"{title} didn't run.";
            problem = ex.Message;
        }
        finally { IsManaging = false; }

        main.Transfer.OnPhoneFilesChanged();
        main.CheckForUnfinishedJobs(); // the banner hides while a change holds the phone
        if (main.HardwareId == c.HardwareId)
        {
            await NavigateAsync(CurrentPath);
            await main.RefreshFreeSpaceAsync();
        }
        BrowseStatus = status;
        if (problem != null) MessageBox.Show(problem, title + " on phone", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
