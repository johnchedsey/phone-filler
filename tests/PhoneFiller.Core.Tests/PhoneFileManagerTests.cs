using PhoneFiller.Core.Device;
using PhoneFiller.Core.Transfer;

namespace PhoneFiller.Core.Tests;

/// <summary>Rename, move and delete on the Phone page: only inside the target, never anything protected.</summary>
public sealed class PhoneFileManagerTests : IDisposable
{
    private const string Music = "/storage/emulated/0/Music";
    private const string Bang = Music + "/!Music";
    private const string Deep = Music + "/Old/Keepers";
    private static readonly string[] Protected = [Bang, Deep];

    private readonly string _locks = Path.Combine(Path.GetTempPath(), "pf-manage-" + Guid.NewGuid().ToString("N"));
    private readonly FakeDeviceClient _phone = new();

    public PhoneFileManagerTests()
    {
        _phone.Files[Bang + "/keep.mp3"] = 10;
        _phone.Files[Deep + "/keep2.mp3"] = 20;
        _phone.Files[Music + "/Abba/Gold/1.mp3"] = 100;
        _phone.Files[Music + "/Abba/Gold/2.mp3"] = 200;
        _phone.Files[Music + "/Beck/x.mp3"] = 300;
        _phone.Files[Music + "/loose.mp3"] = 5;
        _phone.Files["/storage/emulated/0/DCIM/photo.jpg"] = 1000;
    }

    public void Dispose()
    {
        try { Directory.Delete(_locks, true); } catch { /* temp */ }
    }

    private PhoneFileManager Manager(string? target = Music, TimeSpan? deleteTimeout = null) =>
        new(new SafeDeviceClient(_phone, () => Protected), FakeDeviceClient.Serial, FakeDeviceClient.HardwareId, target, () => Protected, _locks)
        { DeleteTimeout = deleteTimeout ?? TimeSpan.FromMinutes(1) };

    [Theory]
    [InlineData(Music)]
    [InlineData("/sdcard/music/")]
    [InlineData("/storage/emulated/0")]
    [InlineData("/storage/emulated/0/DCIM/photo.jpg")]
    [InlineData("/storage/emulated/0/Music2/a.mp3")]
    [InlineData(Music + "/../DCIM")]
    [InlineData(Bang)]
    [InlineData(Music + "/!MUSIC/keep.mp3")]
    [InlineData(Music + "/Old")]
    [InlineData("")]
    public async Task Refuses_the_target_itself_anything_outside_it_and_anything_protected(string path)
    {
        var before = _phone.Files.ToDictionary();
        await Assert.ThrowsAsync<ProtectedPathException>(() => Manager().DeleteAsync([Music + "/Beck", path])); // the whole batch
        await Assert.ThrowsAsync<ProtectedPathException>(() => Manager().MoveAsync([path], Music + "/Abba"));
        await Assert.ThrowsAsync<ProtectedPathException>(() => Manager().RenameAsync(path, "New"));
        Assert.Equal(before, _phone.Files);
        Assert.Empty(_phone.Deletes);
    }

    [Fact]
    public async Task Nothing_can_be_changed_without_a_target()
    {
        await Assert.ThrowsAsync<ProtectedPathException>(() => Manager(target: null).DeleteAsync([Music + "/Beck"]));
        Assert.Empty(_phone.Deletes);
    }

    [Fact]
    public async Task Counts_then_deletes_folders_and_files()
    {
        var entries = (await _phone.ListDirectoryAsync(FakeDeviceClient.Serial, Music)).Where(e => e.Name is "Abba" or "loose.mp3").ToList();
        Assert.Equal(new ManagedContents(1, 1, 3, 305), await Manager().MeasureAsync(entries));

        var r = await Manager().DeleteAsync(entries.Select(e => e.FullPath).ToList());
        Assert.True(r.Ok);
        Assert.Equal(2, r.Done.Count);
        Assert.Equal(4, _phone.Files.Count); // two protected, Beck, the photo
    }

    [Fact]
    public async Task A_failed_count_is_an_error_not_an_empty_folder()
    {
        _phone.ListingsFail = true;
        await Assert.ThrowsAsync<DeviceException>(() => Manager().MeasureAsync([new RemoteEntry("Abba", Music + "/Abba", true, 0)]));
    }

    [Fact]
    public async Task Move_takes_the_folder_along_and_never_overwrites()
    {
        _phone.Files[Music + "/Beck/loose.mp3"] = 77;
        var r = await Manager().MoveAsync([Music + "/Abba", Music + "/loose.mp3"], Music + "/Beck");
        Assert.Equal([Music + "/Abba"], r.Done);
        Assert.Equal(Music + "/loose.mp3", Assert.Single(r.Failed).Path);
        Assert.Equal(100, _phone.Files[Music + "/Beck/Abba/Gold/1.mp3"]);
        Assert.Equal(77, _phone.Files[Music + "/Beck/loose.mp3"]);
        Assert.Equal(5, _phone.Files[Music + "/loose.mp3"]);
    }

    [Theory]
    [InlineData(Bang)]
    [InlineData(Bang + "/Sub")]
    [InlineData("/storage/emulated/0/DCIM")]
    [InlineData(Music + "/Abba")]
    [InlineData(Music + "/Abba/Gold")]
    [InlineData(Music)] // already there
    public async Task Move_refuses_bad_destinations(string destination)
    {
        await Assert.ThrowsAsync<ProtectedPathException>(() => Manager().MoveAsync([Music + "/Abba"], destination));
        Assert.True(_phone.Files.ContainsKey(Music + "/Abba/Gold/1.mp3"));
    }

    [Fact]
    public async Task Moving_up_to_the_target_itself_is_allowed()
    {
        Assert.True((await Manager().MoveAsync([Music + "/Abba/Gold"], Music)).Ok);
        Assert.True(_phone.Files.ContainsKey(Music + "/Gold/1.mp3"));
    }

    [Fact]
    public async Task Rename_works_and_refuses_a_name_in_use()
    {
        Assert.True((await Manager().RenameAsync(Music + "/Abba", " ABBA Gold ")).Ok);
        Assert.True(_phone.Files.ContainsKey(Music + "/ABBA Gold/Gold/1.mp3"));
        Assert.False((await Manager().RenameAsync(Music + "/ABBA Gold", "beck")).Ok);
        Assert.Equal(300, _phone.Files[Music + "/Beck/x.mp3"]);
    }

    [Fact]
    public async Task Rename_can_change_only_the_case()
    {
        Assert.True((await Manager().RenameAsync(Music + "/Abba", "ABBA")).Ok);
        Assert.Contains(Music + "/ABBA/Gold/1.mp3", _phone.Files.Keys.ToList(), StringComparer.Ordinal);
        Assert.DoesNotContain(_phone.Files.Keys, k => k.Contains("phonefiller-rename"));
    }

    [Fact]
    public async Task A_case_rename_cut_off_halfway_says_where_the_file_is()
    {
        _phone.OnMove = n => { if (n == 1) _phone.Connected = false; };
        var r = await Manager().RenameAsync(Music + "/Abba", "ABBA");
        Assert.Contains("phonefiller-rename-", Assert.Single(r.Failed).Reason);
    }

    [Fact]
    public async Task A_case_rename_whose_first_answer_is_lost_says_where_the_file_is()
    {
        _phone.OnMove = _ => { _phone.Connected = false; throw new IOException("gone"); };
        var r = await Manager().RenameAsync(Music + "/loose.mp3", "Loose.mp3");
        Assert.Contains("phonefiller-rename-", Assert.Single(r.Failed).Reason);
    }

    [Fact]
    public async Task A_case_rename_whose_first_answer_is_lost_is_put_back_if_the_phone_is_still_there()
    {
        _phone.OnMove = n => { if (n == 1) throw new IOException("gone"); };
        var r = await Manager().RenameAsync(Music + "/loose.mp3", "Loose.mp3");
        Assert.Single(r.Failed);
        Assert.Equal(5, _phone.Files[Music + "/loose.mp3"]);
        Assert.DoesNotContain(_phone.Files.Keys, k => k.Contains("phonefiller-rename"));
    }

    [Fact]
    public async Task A_name_that_ends_in_a_space_is_not_mistaken_for_the_one_without()
    {
        _phone.Files[Music + "/Live/a.mp3"] = 1;
        _phone.Files[Music + "/Live /b.mp3"] = 2;
        var spaced = (await _phone.ListDirectoryAsync(FakeDeviceClient.Serial, Music)).Single(e => e.Name == "Live ");
        Assert.Equal(2, (await Manager().MeasureAsync([spaced])).Bytes);
        Assert.True((await Manager().DeleteAsync([spaced.FullPath])).Ok);
        Assert.Equal(Music + "/Live ", Assert.Single(_phone.Deletes));
        Assert.True(_phone.Files.ContainsKey(Music + "/Live/a.mp3"));
        Assert.False(_phone.Files.ContainsKey(Music + "/Live /b.mp3"));
    }

    [Theory]
    [InlineData(Bang + " ")]
    [InlineData(Bang + " /keep.mp3")]
    [InlineData(Music + "/Old ")]
    public void Protection_ignores_spaces_around_names(string path) =>
        Assert.NotNull(PhoneFileManager.BlockedReason(path, Music, Protected));

    [Theory]
    [InlineData("", false)]
    [InlineData("  ", false)]
    [InlineData("a/b", false)]
    [InlineData("what?", false)]
    [InlineData("..", false)]
    [InlineData("end.", false)]
    [InlineData("Sigur Rós (live)", true)]
    [InlineData("song.mp3", true)]
    public void Checks_names(string name, bool ok) => Assert.Equal(ok, PhoneFileManager.NameProblem(name) == null);

    [Fact]
    public async Task One_failure_does_not_stop_the_rest_but_a_lost_phone_does()
    {
        string[] all = [Music + "/Abba", Music + "/Beck", Music + "/loose.mp3"];
        _phone.OnDelete = p => { if (p.EndsWith("Abba")) throw new DeviceException("busy"); };
        var r = await Manager().DeleteAsync(all);
        Assert.Equal(2, r.Done.Count);
        Assert.Single(r.Failed);

        _phone.OnDelete = _ => { _phone.Connected = false; throw new IOException("gone"); };
        r = await Manager().DeleteAsync(all);
        Assert.Empty(r.Done);
        Assert.Contains("partly", Assert.Single(r.Failed).Reason);
        Assert.Equal(all[1..], r.NotTried);
    }

    [Fact]
    public async Task A_phone_that_goes_quiet_does_not_hang_the_delete()
    {
        _phone.DeletesHang = true;
        var r = await Manager(deleteTimeout: TimeSpan.FromMilliseconds(100)).DeleteAsync([Music + "/Abba", Music + "/Beck"]);
        Assert.Single(r.Failed);
        Assert.Equal([Music + "/Beck"], r.NotTried);
    }

    [Fact]
    public async Task Refuses_while_a_transfer_holds_the_phone_and_releases_it_afterwards()
    {
        using (DeviceLease.TryAcquire(_locks, FakeDeviceClient.HardwareId))
            await Assert.ThrowsAsync<PhoneBusyException>(() => Manager().DeleteAsync([Music + "/Beck"]));
        Assert.Empty(_phone.Deletes);
        Assert.True((await Manager().DeleteAsync([Music + "/Beck"])).Ok);
        Assert.False(DeviceLease.IsHeld(_locks, FakeDeviceClient.HardwareId));
    }
}
