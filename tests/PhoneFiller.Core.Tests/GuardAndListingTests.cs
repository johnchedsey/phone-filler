using PhoneFiller.Core.Device;

namespace PhoneFiller.Core.Tests;

/// <summary>SafeDeviceClient's rules for odd path shapes, and listings that must never fail silently.</summary>
public class GuardAndListingTests
{
    private const string Music = "/storage/emulated/0/Music";
    private const string Bang = Music + "/!Music";

    private static SafeDeviceClient Guarded(FakeDeviceClient? inner = null) => new(inner ?? new FakeDeviceClient(), () => [Bang]);

    // ------------------------------------------------------------------ SafeDeviceClient (finding 7)

    [Theory]
    [InlineData(Music + "/x/../!Music/a.mp3")]
    [InlineData(Music + "/./!Music/a.mp3")]
    [InlineData(Music + "/Artist/..")]
    [InlineData(Music + "/a/../../Music/!Music")]
    public async Task Dot_segments_are_refused_for_every_write(string path)
    {
        var phone = Guarded();
        await Assert.ThrowsAsync<ProtectedPathException>(() => phone.PushFileAsync("x", "nope", path, null));
        await Assert.ThrowsAsync<ProtectedPathException>(() => phone.MakeDirectoryAsync("x", path));
        await Assert.ThrowsAsync<ProtectedPathException>(() => phone.DeleteAsync("x", path));
        await Assert.ThrowsAsync<ProtectedPathException>(() => phone.MoveAsync("x", path, Music + "/b.mp3"));
        await Assert.ThrowsAsync<ProtectedPathException>(() => phone.MoveAsync("x", Music + "/b.mp3", path));
    }

    [Fact]
    public async Task Names_that_merely_contain_dots_are_fine()
    {
        var inner = new FakeDeviceClient();
        var phone = Guarded(inner);
        await phone.MakeDirectoryAsync("x", Music + "/Mr. Bungle/...And Justice for All");
        await phone.DeleteAsync("x", Music + "/Mr. Bungle/a..b.mp3");
        Assert.Contains(Music + "/Mr. Bungle/...And Justice for All", inner.Dirs);
    }

    [Fact]
    public async Task Moving_a_folder_that_holds_a_protected_folder_is_refused()
    {
        var phone = Guarded();
        await Assert.ThrowsAsync<ProtectedPathException>(() => phone.MoveAsync("x", Music, "/storage/emulated/0/Elsewhere"));
        await Assert.ThrowsAsync<ProtectedPathException>(() => phone.MoveAsync("x", Bang, Music + "/Renamed"));
    }

    [Theory]
    [InlineData("/sdcard/Music/!Music/a.mp3")]
    [InlineData("/storage/self/primary/Music/!Music/a.mp3")]
    [InlineData("/mnt/sdcard/MUSIC/!music/a.mp3")]
    [InlineData("/storage/emulated/0/Music/!Music/")]
    [InlineData("\\storage\\emulated\\0\\Music\\!Music\\a.mp3")]
    [InlineData("/storage//emulated/0/Music//!Music/a.mp3")]
    public async Task Every_alias_of_a_protected_path_is_guarded(string path)
    {
        var phone = Guarded();
        await Assert.ThrowsAsync<ProtectedPathException>(() => phone.PushFileAsync("x", "nope", path, null));
        await Assert.ThrowsAsync<ProtectedPathException>(() => phone.MakeDirectoryAsync("x", path));
        await Assert.ThrowsAsync<ProtectedPathException>(() => phone.DeleteAsync("x", path));
        await Assert.ThrowsAsync<ProtectedPathException>(() => phone.MoveAsync("x", path, Music + "/b.mp3"));
        await Assert.ThrowsAsync<ProtectedPathException>(() => phone.MoveAsync("x", Music + "/b.mp3", path));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/storage")]
    [InlineData("/storage/emulated")]
    [InlineData("/storage/emulated/0")]
    [InlineData("/storage/emulated/10")]
    [InlineData("/storage/1234-ABCD")]
    [InlineData("/sdcard/")]
    [InlineData("")]
    public async Task Storage_roots_are_never_deleted(string path) =>
        await Assert.ThrowsAsync<ProtectedPathException>(() => new SafeDeviceClient(new FakeDeviceClient(), () => []).DeleteAsync("x", path));

    [Fact]
    public async Task Rename_never_overwrites()
    {
        var inner = new FakeDeviceClient();
        inner.Files[Music + "/a.mp3.partial"] = 5;
        inner.Files[Music + "/a.mp3"] = 9;
        await Assert.ThrowsAsync<DestinationExistsException>(() => Guarded(inner).MoveAsync("x", Music + "/a.mp3.partial", Music + "/a.mp3"));
        Assert.Equal(9, inner.Files[Music + "/a.mp3"]);
    }

    // ------------------------------------------------------------------ listing markers (finding 6)

    [Fact]
    public void Complete_listing_is_returned()
    {
        var body = ShellOutput.ListingBody("regular file|5|/sdcard/Music/a.mp3\ndirectory|0|/sdcard/Music/B\n__RC=0\n", "Music");
        Assert.Equal("regular file|5|/sdcard/Music/a.mp3\ndirectory|0|/sdcard/Music/B\n", body);
    }

    [Fact]
    public void Empty_folder_and_missing_folder_are_told_apart()
    {
        Assert.Equal("", ShellOutput.ListingBody("__RC=0\n", "Music"));
        Assert.Null(ShellOutput.ListingBody("__NODIR\n", "Music"));
        Assert.Null(ShellOutput.ListingBody("__NODIR\r\n", "Music"));
    }

    [Theory]
    [InlineData("")]                                                   // connection dropped before any output
    [InlineData("regular file|5|/sdcard/Music/a.mp3\nregular fi")]     // dropped mid-listing
    [InlineData("regular file|5|/sdcard/Music/a.mp3\n__RC=")]          // dropped inside the marker
    [InlineData("regular file|5|/sdcard/Music/__RC=0")]                // a file name that ends like the marker
    [InlineData("__RC=1\n")]                                           // find failed
    [InlineData("regular file|5|/sdcard/Music/a.mp3\n__RC=1\n")]       // partial listing, then an error
    public void Failed_or_cut_off_listings_throw(string output) =>
        Assert.Throws<DeviceException>(() => ShellOutput.ListingBody(output, "Music"));

    [Fact]
    public void Listing_command_reports_a_missing_folder_explicitly()
    {
        var cmd = ShellOutput.ListingCommand("'/sdcard/Music/'", "find '/sdcard/Music/' -type f");
        Assert.Contains("[ -d '/sdcard/Music/' ]", cmd);
        Assert.Contains("__RC=$?", cmd);
        Assert.Contains("__NODIR", cmd);
    }

    [Theory]
    [InlineData("R5CT12345", false, false)]
    [InlineData("emulator-5554", false, false)]
    [InlineData("192.168.1.20:5555", true, true)]
    [InlineData("adb-R5CT12345-AbCdEf._adb-tls-connect._tcp", true, true)]
    [InlineData("localhost:5555", true, false)]
    [InlineData("127.0.0.1:5555", true, false)]
    public void Serial_kinds(string serial, bool network, bool wifi)
    {
        Assert.Equal(network, AdbClient.IsNetworkSerial(serial));
        Assert.Equal(wifi, AdbClient.IsWifiSerial(serial));
    }
}
