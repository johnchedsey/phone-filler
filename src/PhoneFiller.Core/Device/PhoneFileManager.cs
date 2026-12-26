using PhoneFiller.Core.Transfer;

namespace PhoneFiller.Core.Device;

/// <summary>What a delete would remove, for the confirmation prompt.</summary>
public sealed record ManagedContents(int Folders, int LooseFiles, int TotalFiles, long Bytes);

/// <param name="Done">The items that were changed.</param>
/// <param name="Failed">The items that weren't (or may be only partly changed), with the reason.</param>
/// <param name="NotTried">The items left alone because the phone stopped answering.</param>
public sealed record ManageResult(
    IReadOnlyList<string> Done, IReadOnlyList<(string Path, string Reason)> Failed, IReadOnlyList<string> NotTried)
{
    public bool Ok => Failed.Count == 0 && NotTried.Count == 0;
}

/// <summary>Another Phone Filler transfer or change is writing to this phone.</summary>
public sealed class PhoneBusyException() : DeviceException("Another Phone Filler transfer is writing to this phone. Try again when it has finished.");

/// <summary>
/// Renames, moves and permanently deletes files and folders on one phone, only strictly inside its target folder and never
/// anything that is, is inside, or contains a protected folder, except files and folders the user unlocked inside a protected one.
/// A batch with any item that isn't allowed is refused as a whole. Nothing is ever overwritten. Each batch holds the phone's
/// <see cref="DeviceLease"/>.
/// </summary>
/// <param name="device">The guarded client for this phone, which knows the same unlocked files and folders.</param>
/// <param name="unlockedFolders">Files and folders inside a protected folder that may be changed. The caller updates its list after a
/// rename, move or delete (<see cref="ProtectedPaths.UnlockedAfterRename"/>, <see cref="ProtectedPaths.UnlockedAfterRemoval"/>).</param>
public sealed class PhoneFileManager(
    SafeDeviceClient device, string serial, string hardwareId, string? target, Func<IReadOnlyCollection<string>> protectedFolders, string leaseDir,
    Func<IReadOnlyCollection<string>>? unlockedFolders = null)
{
    private IReadOnlyCollection<string> Unlocked => unlockedFolders?.Invoke() ?? [];

    /// <summary>Listing, renaming and moving are quick; a phone that doesn't answer in this time has gone quiet.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>Deleting a big folder can take the phone a while.</summary>
    public TimeSpan DeleteTimeout { get; init; } = TimeSpan.FromMinutes(5);

    // ------------------------------------------------------------------ rules

    /// <summary>Why this file or folder can't be renamed, moved or deleted, or null if it can.</summary>
    public static string? BlockedReason(
        string path, string? target, IReadOnlyCollection<string> protectedFolders, IReadOnlyCollection<string>? unlockedFolders = null)
    {
        if (string.IsNullOrWhiteSpace(target)) return "Set a target folder first: only files and folders inside it can be changed.";
        if (string.IsNullOrWhiteSpace(path) || RemotePath.HasDotSegment(path)) return "This isn't a valid phone path.";
        if (RemotePath.IsSame(path, target)) return "This is the target folder itself. Only what is inside it can be changed.";
        if (!RemotePath.IsSameOrInside(path, target)) return $"Only files and folders inside the target folder ({target}) can be changed.";
        if (ProtectedPaths.Locking(path, protectedFolders, unlockedFolders) is { } by)
            return RemotePath.IsSame(by, path) ? $"🔒 {RemotePath.FileName(path)} is protected." : $"🔒 {RemotePath.FileName(path)} is inside the protected folder {by}.";
        if (ProtectedPaths.ContainsProtected(path, protectedFolders)) return $"🔒 {RemotePath.FileName(path)} contains a protected folder.";
        return null;
    }

    /// <summary>
    /// Why this file or folder can't be unlocked for changes by hand, or null if it can. Only what is inside a protected folder can:
    /// the protected folder itself is unprotected instead.
    /// </summary>
    public static string? UnlockBlockedReason(
        string path, string? target, IReadOnlyCollection<string> protectedFolders, IReadOnlyCollection<string>? unlockedFolders)
    {
        if (string.IsNullOrWhiteSpace(path) || RemotePath.HasDotSegment(path)) return "This isn't a valid phone path.";
        var name = RemotePath.FileName(path);
        if (ProtectedPaths.Covering(path, protectedFolders) == null) return $"{name} isn't inside a protected folder, so there is nothing to unlock.";
        if (ProtectedPaths.UnlockedBy(path, unlockedFolders) is { } u && ProtectedPaths.Locking(path, protectedFolders, unlockedFolders) == null)
            return RemotePath.IsSame(u, path) ? $"{name} is already unlocked." : $"{name} is already unlocked, because it is inside {u}.";
        // As if it were unlocked: whatever still blocks it can't be solved by unlocking.
        if (ProtectedPaths.Locking(path, protectedFolders, [path]) != null)
            return $"{name} is a protected folder itself. Unlock what is inside it, or remove its protected status.";
        return BlockedReason(path, target, protectedFolders, [path]);
    }

    /// <summary>Why <paramref name="paths"/> can't be moved into <paramref name="destination"/>, or null if they can.</summary>
    public static string? DestinationBlockedReason(
        IReadOnlyCollection<string> paths, string destination, string? target, IReadOnlyCollection<string> protectedFolders,
        IReadOnlyCollection<string>? unlockedFolders = null)
    {
        if (string.IsNullOrWhiteSpace(target) || RemotePath.HasDotSegment(destination) || !RemotePath.IsSameOrInside(destination, target))
            return "Items can only be moved to the target folder or a folder inside it.";
        if (ProtectedPaths.Locking(destination, protectedFolders, unlockedFolders) is { } by)
            return ProtectedPaths.ContainsUnlocked(destination, unlockedFolders)
                ? $"🔒 {RemotePath.FileName(destination)} is protected. Only folders you unlocked inside it can take files."
                : $"🔒 {by} is protected.";
        if (paths.FirstOrDefault(p => RemotePath.IsSameOrInside(destination, p)) is { } self)
            return $"{RemotePath.FileName(self)} can't be moved into itself.";
        if (paths.Count > 0 && paths.All(p => RemotePath.IsSame(RemotePath.Parent(p), destination))) return "The items are already in this folder.";
        return null;
    }

    /// <summary>
    /// The items a move would take out of a protected folder, to a place where the next Replace deletes them. The user
    /// should be warned first.
    /// </summary>
    public static IReadOnlyList<string> LosingProtection(IEnumerable<string> paths, string destination, IReadOnlyCollection<string> protectedFolders) =>
        ProtectedPaths.IsProtected(destination, protectedFolders) ? [] : paths.Where(p => ProtectedPaths.IsProtected(p, protectedFolders)).ToList();

    /// <summary>Why this can't be a file or folder name on the phone, or null if it can.</summary>
    public static string? NameProblem(string? name)
    {
        var n = RemotePath.Compose((name ?? "").Trim());
        if (n.Length == 0) return "Type a name.";
        if (RemotePath.SanitizeSegment(n, "") == n) return null;
        return n.Any(c => c < 32 || "\\/:*?\"<>|".Contains(c)) ? "A name can't contain \\ / : * ? \" < > |"
            : n.EndsWith('.') ? "A name can't end with a dot."
            : "This name is too long.";
    }

    private void Allow(IEnumerable<string> paths, params string[] alsoUnlocked)
    {
        foreach (var p in paths)
            if (BlockedReason(p, target, protectedFolders(), [.. Unlocked, .. alsoUnlocked]) is { } why) throw new ProtectedPathException(why);
    }

    // ------------------------------------------------------------------ operations

    /// <summary>Counts what deleting these entries would remove. Throws if a folder can't be listed completely.</summary>
    public async Task<ManagedContents> MeasureAsync(IReadOnlyList<RemoteEntry> entries, CancellationToken ct = default)
    {
        int folders = 0, loose = 0, total = 0;
        long bytes = 0;
        foreach (var e in entries)
        {
            if (!e.IsDirectory) { loose++; total++; bytes += e.Size; continue; }
            folders++;
            var files = await Limited(t => device.ListFilesRecursiveAsync(serial, e.FullPath, t), Timeout, ct);
            total += files.Count;
            bytes += files.Sum(f => f.Size);
        }
        return new ManagedContents(folders, loose, total, bytes);
    }

    /// <summary>Permanently deletes files and folders (with everything in them).</summary>
    public Task<ManageResult> DeleteAsync(IReadOnlyList<string> paths, IProgress<int>? done = null, CancellationToken ct = default)
    {
        Allow(paths);
        return RunAsync(paths, p => Limited(async t => { await device.DeleteAsync(serial, p, t); return true; }, DeleteTimeout, ct),
            "It may be partly deleted.", done, ct);
    }

    /// <summary>Moves files and folders into another folder. A name that is already there is left as it is and reported.</summary>
    public Task<ManageResult> MoveAsync(IReadOnlyList<string> paths, string destination, IProgress<int>? done = null, CancellationToken ct = default)
    {
        Allow(paths);
        if (DestinationBlockedReason(paths, destination, target, protectedFolders(), Unlocked) is { } why) throw new ProtectedPathException(why);
        return RunAsync(paths, p => MoveOneAsync(device, p, RemotePath.Combine(destination, RemotePath.FileName(p)), ct), "It may or may not have moved.", done, ct);
    }

    /// <summary>Renames one file or folder in place.</summary>
    public Task<ManageResult> RenameAsync(string path, string newName, CancellationToken ct = default)
    {
        Allow([path]);
        if (NameProblem(newName) is { } problem) throw new DeviceException(problem);
        var to = RemotePath.Combine(RemotePath.Parent(path), RemotePath.Compose(newName.Trim()));
        var temp = RemotePath.Combine(RemotePath.Parent(path), "phonefiller-rename-" + Guid.NewGuid().ToString("N")[..8] + Path.GetExtension(to));
        var guard = device;
        if (Unlocked.Any(u => RemotePath.IsSame(u, path)) && ProtectedPaths.IsProtected(path, protectedFolders()))
        {
            // The new name of something unlocked is in the locked folder around it. Nothing there is overwritten, and the name of
            // a protected folder is still refused.
            Allow([to], to);
            guard = device.AlsoUnlocking(path, to, temp);
        }
        else Allow([to]); // e.g. the name of a protected folder that isn't on the phone right now
        return RunAsync([path], p => RenameOneAsync(guard, p, to, temp, ct), "It may or may not have been renamed.", null, ct);
    }

    private Task<bool> MoveOneAsync(SafeDeviceClient guard, string from, string to, CancellationToken ct) =>
        Limited(async t => { await guard.MoveAsync(serial, from, to, t); return true; }, Timeout, ct);

    private async Task<bool> RenameOneAsync(SafeDeviceClient guard, string from, string to, string temp, CancellationToken ct)
    {
        if (string.Equals(RemotePath.Normalize(from), to, StringComparison.Ordinal)) return true;
        if (!RemotePath.IsSame(from, to)) return await MoveOneAsync(guard, from, to, ct);

        // Only the case or accent spelling changes. To Android both names are the same file, so the new one "exists"
        // already: go through a temporary name.
        var atTemp = false;
        try
        {
            await MoveOneAsync(guard, from, temp, ct);
            atTemp = true;
            return await MoveOneAsync(guard, temp, to, ct);
        }
        catch (Exception ex) when (ex is DeviceException or IOException)
        {
            // Also when the first move failed: the phone may have done it before the connection dropped.
            try { await MoveOneAsync(guard, temp, from, CancellationToken.None); }
            catch (Exception back)
            {
                if (!atTemp && back is not NoAnswerException && await IsThereAsync(from)) throw ex; // it never moved
                throw new DeviceException($"The rename stopped halfway. {(atTemp ? "Look" : "If it is gone, look")} for it under the name \"{RemotePath.FileName(temp)}\". {ex.Message}", ex);
            }
            throw;
        }
    }

    private async Task<bool> IsThereAsync(string path)
    {
        try { return await Limited(t => device.GetFileSizeAsync(serial, path, t), Timeout, CancellationToken.None) != null; }
        catch (Exception ex) when (ex is DeviceException or IOException) { return false; }
    }

    /// <summary>Runs one step per item. A failed item doesn't stop the rest, unless the phone has gone.</summary>
    private async Task<ManageResult> RunAsync(
        IReadOnlyList<string> paths, Func<string, Task<bool>> step, string ifUnsure, IProgress<int>? progress, CancellationToken ct)
    {
        using var lease = DeviceLease.TryAcquire(leaseDir, hardwareId) ?? throw new PhoneBusyException();
        var done = new List<string>();
        var failed = new List<(string, string)>();
        for (var i = 0; i < paths.Count; i++)
        {
            try
            {
                await step(paths[i]);
                done.Add(paths[i]);
            }
            catch (DestinationExistsException) { failed.Add((paths[i], "Something with this name is already there.")); }
            catch (ProtectedPathException ex) { failed.Add((paths[i], ex.Message)); }
            catch (Exception ex) when (ex is DeviceException or IOException)
            {
                failed.Add((paths[i], $"{ifUnsure} {ex.Message}"));
                if (ex is NoAnswerException || !await IsConnectedAsync())
                    return new ManageResult(done, failed, paths.Skip(i + 1).ToList());
            }
            progress?.Report(i + 1);
        }
        return new ManageResult(done, failed, []);

        async Task<bool> IsConnectedAsync()
        {
            try { return (await Limited(t => device.ListDevicesAsync(t), TimeSpan.FromSeconds(10), ct)).Any(d => d.Serial == serial && d.IsReady); }
            catch (Exception ex) when (ex is DeviceException or IOException) { return false; }
        }
    }

    private sealed class NoAnswerException() : DeviceException("The phone stopped answering.");

    private static async Task<T> Limited<T>(Func<CancellationToken, Task<T>> request, TimeSpan limit, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        try { return await request(cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new NoAnswerException(); }
    }
}
