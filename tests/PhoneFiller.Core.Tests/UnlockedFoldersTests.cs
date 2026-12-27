using System.Text.Json;
using PhoneFiller.Core.Device;
using PhoneFiller.Core.Settings;

namespace PhoneFiller.Core.Tests;

/// <summary>Files and folders unlocked inside a protected folder: changed by hand on the Phone page, still protected from everything else.</summary>
public sealed class UnlockedFoldersTests : IDisposable
{
    private const string Music = "/storage/emulated/0/Music";
    private const string Bang = Music + "/!Music";
    private const string Beck = Bang + "/Beck";
    private const string Abba = Bang + "/Abba";
    private const string Gold = Abba + "/Gold";
    private static readonly string[] Protected = [Bang];

    private readonly string _locks = Path.Combine(Path.GetTempPath(), "pf-unlock-" + Guid.NewGuid().ToString("N"));
    private readonly FakeDeviceClient _phone = new();
    private IReadOnlyList<string> _unlocked = [Beck, Gold];

    public UnlockedFoldersTests()
    {
        _phone.Files[Bang + "/keep.mp3"] = 10;
        _phone.Files[Beck + "/Odelay/1.mp3"] = 20;
        _phone.Files[Beck + "/Odelay/2.mp3"] = 30;
        _phone.Files[Gold + "/1.mp3"] = 40;
        _phone.Files[Abba + "/Arrival/1.mp3"] = 50;
        _phone.Files[Music + "/Random/x.mp3"] = 60;
    }

    public void Dispose()
    {
        try { Directory.Delete(_locks, true); } catch { /* temp */ }
    }

    private SafeDeviceClient Guard(string[]? prot = null) => new(_phone, () => prot ?? Protected, () => _unlocked);

    private PhoneFileManager Manager(string target = Music, string[]? prot = null) =>
        new(Guard(prot), FakeDeviceClient.Serial, FakeDeviceClient.HardwareId, target, () => prot ?? Protected, _locks, () => _unlocked);

    private bool Has(string path) => _phone.Files.Keys.Any(k => RemotePath.IsSameOrInside(k, path));

    [Fact]
    public async Task An_unlocked_folder_and_what_is_in_it_can_be_deleted()
    {
        Assert.True((await Manager().DeleteAsync([Beck + "/Odelay/1.mp3"])).Ok);
        Assert.True((await Manager().DeleteAsync([Gold])).Ok); // the unlocked folder itself
        Assert.False(Has(Gold));
        Assert.True(Has(Abba + "/Arrival/1.mp3"));
        Assert.True(Has(Beck + "/Odelay/2.mp3"));
    }

    [Theory]
    [InlineData(Bang)]
    [InlineData(Bang + "/keep.mp3")]
    [InlineData(Abba)] // holds an unlocked folder, but also locked ones
    [InlineData(Abba + "/Arrival")]
    [InlineData(Bang + "/Beck2")]
    [InlineData(Beck + "/../Abba")]
    public async Task The_rest_of_the_protected_folder_stays_locked(string path)
    {
        var before = _phone.Files.ToDictionary();
        await Assert.ThrowsAsync<ProtectedPathException>(() => Manager().DeleteAsync([Beck, path])); // the whole batch
        await Assert.ThrowsAsync<ProtectedPathException>(() => Manager().MoveAsync([path], Beck));
        await Assert.ThrowsAsync<ProtectedPathException>(() => Manager().RenameAsync(path, "New"));
        await Assert.ThrowsAsync<ProtectedPathException>(() => Manager().MoveAsync([Music + "/Random"], path));
        // And at the guard, without the manager's own check.
        await Assert.ThrowsAsync<ProtectedPathException>(() => Guard().DeleteAsync("s", path));
        await Assert.ThrowsAsync<ProtectedPathException>(() => Guard().MakeDirectoryAsync("s", path + "/New"));
        Assert.Equal(before, _phone.Files);
    }

    [Fact]
    public async Task A_client_without_the_unlocked_list_still_refuses()
    {
        var transfers = new SafeDeviceClient(_phone, () => Protected); // what transfers and Replace use
        await Assert.ThrowsAsync<ProtectedPathException>(() => transfers.DeleteAsync("s", Beck));
        await Assert.ThrowsAsync<ProtectedPathException>(() => transfers.MoveAsync("s", Music + "/Random/x.mp3", Beck + "/x.mp3"));
        await Assert.ThrowsAsync<ProtectedPathException>(() => transfers.MakeDirectoryAsync("s", Beck + "/New"));
    }

    [Fact]
    public async Task Things_can_be_moved_in_out_and_between_unlocked_folders()
    {
        Assert.True((await Manager().MoveAsync([Music + "/Random/x.mp3"], Beck)).Ok);
        Assert.True((await Manager().MoveAsync([Beck + "/Odelay"], Gold)).Ok);
        Assert.True((await Manager().MoveAsync([Gold], Music + "/Random")).Ok);
        Assert.True(Has(Beck + "/x.mp3"));
        Assert.True(Has(Music + "/Random/Gold/Odelay/1.mp3"));
        await Assert.ThrowsAsync<ProtectedPathException>(() => Manager().MoveAsync([Beck], Bang)); // the parent is locked
    }

    [Fact]
    public async Task An_unlocked_folder_can_be_renamed_in_its_locked_parent()
    {
        Assert.True((await Manager().RenameAsync(Beck, "Beck Hansen")).Ok);
        Assert.True(Has(Bang + "/Beck Hansen/Odelay/1.mp3"));
        Assert.False(Has(Beck));
    }

    [Fact]
    public async Task Renaming_an_unlocked_folder_can_change_only_the_case()
    {
        Assert.True((await Manager().RenameAsync(Beck, "BECK")).Ok);
        Assert.Contains(Bang + "/BECK/Odelay/1.mp3", _phone.Files.Keys.ToList(), StringComparer.Ordinal);
        Assert.DoesNotContain(_phone.Files.Keys, k => k.Contains("phonefiller-rename"));
    }

    [Fact]
    public async Task Renaming_an_unlocked_folder_never_overwrites_or_takes_a_protected_name()
    {
        Assert.False((await Manager().RenameAsync(Beck, "Abba")).Ok);
        Assert.True(Has(Beck + "/Odelay/1.mp3"));
        Assert.Equal(50, _phone.Files[Abba + "/Arrival/1.mp3"]);
        // "Kept" is protected in its own right, though it isn't on the phone now.
        await Assert.ThrowsAsync<ProtectedPathException>(() => Manager(prot: [Bang, Bang + "/Kept"]).RenameAsync(Beck, "Kept"));
    }

    [Fact]
    public async Task A_protected_folder_inside_an_unlocked_one_stays_protected()
    {
        string[] prot = [Bang, Beck + "/Odelay"];
        await Assert.ThrowsAsync<ProtectedPathException>(() => Manager(prot: prot).DeleteAsync([Beck + "/Odelay/1.mp3"]));
        await Assert.ThrowsAsync<ProtectedPathException>(() => Manager(prot: prot).DeleteAsync([Beck]));
        await Assert.ThrowsAsync<ProtectedPathException>(() => Guard(prot).DeleteAsync("s", Beck));
        Assert.NotNull(PhoneFileManager.UnlockBlockedReason(Beck, Music, prot, []));
    }

    [Fact]
    public async Task Unlocking_goes_by_the_exact_name()
    {
        _phone.Files[Beck + " /1.mp3"] = 70; // "Beck " is another folder than "Beck"
        await Assert.ThrowsAsync<ProtectedPathException>(() => Manager().DeleteAsync([Beck + " "]));
        // "Keep" protects "Keep " too, so "Keep " is a protected folder itself, not one inside it.
        _unlocked = [Bang + " "];
        await Assert.ThrowsAsync<ProtectedPathException>(() => Manager().DeleteAsync([Bang + " /1.mp3"]));
        // Case and accent spelling don't make another folder.
        Assert.Null(ProtectedPaths.Locking("/sdcard/music/!MUSIC/Bjo\u0308rk/a.mp3", Protected, [Bang + "/Bj\u00f6rk"]));
    }

    [Fact]
    public async Task Unlocking_does_not_reach_outside_the_target()
    {
        await Assert.ThrowsAsync<ProtectedPathException>(() => Manager(target: Music + "/Random").DeleteAsync([Beck]));
        Assert.Contains("destination folder", PhoneFileManager.UnlockBlockedReason(Beck, Music + "/Random", Protected, []));
    }

    [Theory]
    [InlineData(Abba, true)]
    [InlineData(Abba + "/Arrival", true)]
    [InlineData(Bang, false)] // the protected folder itself
    [InlineData(Beck, false)] // already
    [InlineData(Beck + "/Odelay", false)] // already, through Beck
    [InlineData(Music + "/Random", false)] // not protected
    [InlineData(Abba + "/..", false)]
    public void Only_locked_folders_inside_a_protected_one_can_be_unlocked(string folder, bool can) =>
        Assert.Equal(can, PhoneFileManager.UnlockBlockedReason(folder, Music, Protected, _unlocked) == null);

    [Fact]
    public async Task A_single_file_can_be_unlocked_and_locked_again()
    {
        const string song = Abba + "/Arrival/1.mp3", sibling = Abba + "/Arrival/2.mp3";
        _phone.Files[sibling] = 51;
        Assert.Null(PhoneFileManager.UnlockBlockedReason(song, Music, Protected, _unlocked));
        _unlocked = ProtectedPaths.Unlock(_unlocked, [song]);

        await Assert.ThrowsAsync<ProtectedPathException>(() => Manager().DeleteAsync([sibling]));
        await Assert.ThrowsAsync<ProtectedPathException>(() => Manager().DeleteAsync([Abba + "/Arrival"]));
        await Assert.ThrowsAsync<ProtectedPathException>(() => Manager().MoveAsync([Music + "/Random/x.mp3"], Abba + "/Arrival"));
        await Assert.ThrowsAsync<ProtectedPathException>(() => new SafeDeviceClient(_phone, () => Protected).DeleteAsync("s", song)); // transfers

        Assert.False((await Manager().RenameAsync(song, "2.mp3")).Ok); // never over the song next to it
        Assert.Equal(51, _phone.Files[sibling]);
        const string renamed = Abba + "/Arrival/One.mp3";
        Assert.True((await Manager().RenameAsync(song, "One.mp3")).Ok);
        _unlocked = ProtectedPaths.UnlockedAfterRename(_unlocked, song, renamed);
        Assert.True((await Manager().RenameAsync(renamed, "ONE.mp3")).Ok); // only the case: goes through a temporary name

        var locked = _unlocked.Where(u => !RemotePath.IsSame(u, renamed)).ToList();
        (var open, _unlocked) = (_unlocked, locked);
        await Assert.ThrowsAsync<ProtectedPathException>(() => Manager().DeleteAsync([renamed]));
        _unlocked = open;
        Assert.True((await Manager().DeleteAsync([renamed])).Ok);
        Assert.True(Has(sibling));
        Assert.Equal([Beck, Gold], ProtectedPaths.UnlockedAfterRemoval(_unlocked, [renamed]));
    }

    [Fact]
    public void Unlocking_a_folder_takes_in_the_files_unlocked_in_it()
    {
        Assert.Equal([Beck], ProtectedPaths.Unlock([Beck + "/Odelay/1.mp3"], [Beck]));
        Assert.Contains("already unlocked", PhoneFileManager.UnlockBlockedReason(Beck + "/Odelay/1.mp3", Music, Protected, _unlocked));
    }

    [Fact]
    public void Says_what_a_move_would_leave_unprotected()
    {
        Assert.Equal([Beck], PhoneFileManager.LosingProtection([Beck, Music + "/y.mp3"], Music + "/Random", Protected));
        Assert.Empty(PhoneFileManager.LosingProtection([Beck], Gold, Protected));
    }

    [Fact]
    public void The_list_follows_changes()
    {
        Assert.Equal([Beck, Abba], ProtectedPaths.Unlock(_unlocked, [Abba, Beck + "/Odelay"])); // Abba takes in Gold
        Assert.Equal([Bang + "/Hansen", Gold], ProtectedPaths.UnlockedAfterRename(_unlocked, Beck, Bang + "/Hansen"));
        Assert.Equal(_unlocked, ProtectedPaths.UnlockedAfterRename(_unlocked, Beck + "/Odelay", Beck + "/O"));
        Assert.Equal([Beck], ProtectedPaths.UnlockedAfterRemoval(_unlocked, [Gold, Beck + "/Odelay"]));
        Assert.Equal([Gold], ProtectedPaths.StillUnlocked(_unlocked, [Abba]));
        Assert.Empty(ProtectedPaths.StillUnlocked([Gold], [Gold])); // now protected itself
    }

    [Fact]
    public void Older_settings_load_with_everything_locked_and_the_list_is_saved()
    {
        var old = JsonSerializer.Deserialize<DeviceSettings>("""{"ProtectedFolders":["/a/b/c/d"]}""")!;
        Assert.Empty(old.UnlockedFolders);
        old.UnlockedFolders = ["/a/b/c/d/e"];
        Assert.Equal(["/a/b/c/d/e"], JsonSerializer.Deserialize<DeviceSettings>(JsonSerializer.Serialize(old))!.UnlockedFolders);
    }
}
