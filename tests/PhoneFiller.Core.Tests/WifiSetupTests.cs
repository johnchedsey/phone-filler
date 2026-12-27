using PhoneFiller.Core.Device;
using PhoneFiller.Core.Settings;

namespace PhoneFiller.Core.Tests;

/// <summary>Stands in for adb.exe: replies are scripted per command prefix; each call is recorded.</summary>
internal sealed class FakeAdbCli : IAdbCli
{
    private readonly Dictionary<string, Queue<string>> _replies = [];
    public List<string> Calls { get; } = [];

    /// <summary>Queue replies for commands starting with <paramref name="prefix"/>; the last one repeats.</summary>
    public FakeAdbCli On(string prefix, params string[] replies)
    {
        _replies[prefix] = new Queue<string>(replies);
        return this;
    }

    public Task<(int ExitCode, string Output)> RunAsync(IReadOnlyList<string> args, CancellationToken ct = default, TimeSpan? timeout = null)
    {
        var arguments = string.Join(' ', args);
        Calls.Add(arguments);
        var key = _replies.Keys.Where(arguments.StartsWith).OrderByDescending(k => k.Length).FirstOrDefault();
        if (key == null) return Task.FromResult((1, ""));
        var q = _replies[key];
        var reply = q.Count > 1 ? q.Dequeue() : q.Peek();
        return Task.FromResult((0, reply));
    }
}

public class WifiSetupTests
{
    private const string Header = "List of discovered mdns services\n";
    private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(5);

    [Fact]
    public void Parses_mdns_list_and_phone_serial_from_service_names()
    {
        var list = MdnsService.ParseList(Header +
            "adb-1A2B3C4D-x7Yz9Q\t_adb-tls-connect._tcp\t192.168.1.23:41235\n" +
            "phonefiller-abcd\t_adb-tls-pairing._tcp\t192.168.1.23:37199\n");
        Assert.Equal(2, list.Count);
        Assert.True(list[0].IsConnect);
        Assert.Equal("1A2B3C4D", list[0].PhoneSerial);
        Assert.True(list[1].IsPairing);
        Assert.Null(list[1].PhoneSerial);
        Assert.Equal("R58M-12AB", WifiNames.SerialFromServiceName("adb-R58M-12AB-Qw3rTy._adb-tls-connect._tcp"));
        Assert.Null(WifiNames.SerialFromServiceName("adb-unidentified-Qw3rTy"));
    }

    [Fact]
    public void Qr_payload_uses_the_android_format_and_safe_characters()
    {
        var qr = PairingQr.Create();
        Assert.Matches(@"^WIFI:T:ADB;S:phonefiller-[A-Za-z0-9]{8};P:[A-Za-z0-9]{12};;$", qr.Payload);
        Assert.NotEqual(qr, PairingQr.Create());
    }

    [Theory]
    [InlineData("Successfully paired to 192.168.1.23:37199 [guid=adb-1A2B3C4D-x7Yz9Q]", true, "Paired")]
    [InlineData("Failed: Wrong password or connection was dropped.", false, "changes each time")]
    [InlineData("Failed: Unable to start pairing client.", false, "same Wi-Fi")]
    [InlineData("timed out", false, "didn't answer")]
    public void Explains_pair_results(string output, bool ok, string expected)
    {
        var r = AdbOutput.ParsePair(output);
        Assert.Equal(ok, r.Ok);
        Assert.Contains(expected, r.Message);
        if (ok) Assert.Equal("1A2B3C4D", r.PhoneSerial);
    }

    [Theory]
    [InlineData("connected to 192.168.1.23:41235", true, "Connected")]
    [InlineData("already connected to 192.168.1.23:41235", true, "Connected")]
    [InlineData("failed to authenticate to 192.168.1.23:41235", false, "isn't paired")]
    [InlineData("cannot connect to 192.168.1.23:41235: No connection could be made because the target machine actively refused it. (10061)", false, "port changes")]
    [InlineData("cannot connect to 192.168.1.23:41235: A connection attempt failed because the connected party did not properly respond after a period of time (10060)", false, "same Wi-Fi")]
    public void Explains_connect_results(string output, bool ok, string expected)
    {
        var r = AdbOutput.ParseConnect(output, "192.168.1.23:41235");
        Assert.Equal(ok, r.Ok);
        Assert.Contains(expected, r.Message);
    }

    [Theory]
    [InlineData("32: wlan0: <BROADCAST,MULTICAST,UP> mtu 1500\n    inet 192.168.1.23/24 brd 192.168.1.255 scope global wlan0", "192.168.1.23")]
    [InlineData("192.168.1.0/24 dev wlan0 proto kernel scope link src 192.168.1.23", "192.168.1.23")]
    [InlineData("    inet 127.0.0.1/8 scope host lo", null)]
    [InlineData("", null)]
    public void Finds_phone_wifi_ip(string output, string? expected) => Assert.Equal(expected, WifiNames.ParsePhoneIp(output));

    [Fact]
    public async Task Qr_pairing_waits_for_the_scan_then_pairs_with_the_password()
    {
        var qr = new PairingQr("phonefiller-test", "secret123");
        var cli = new FakeAdbCli()
            .On("mdns services", Header, Header, Header + "phonefiller-test\t_adb-tls-pairing._tcp\t192.168.1.23:37199")
            .On("pair", "Successfully paired to 192.168.1.23:37199 [guid=adb-1A2B3C4D-x7Yz9Q]");
        var r = await new WifiSetup(cli, Fast).PairWithQrAsync(qr, null, CancellationToken.None);
        Assert.True(r.Ok);
        Assert.Equal("1A2B3C4D", r.PhoneSerial);
        Assert.Contains("pair 192.168.1.23:37199 secret123", cli.Calls);
        Assert.Equal(3, cli.Calls.Count(c => c == "mdns services")); // kept looking until the phone appeared
    }

    [Fact]
    public async Task Qr_pairing_can_be_cancelled_while_waiting()
    {
        var cli = new FakeAdbCli().On("mdns services", Header);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new WifiSetup(cli, Fast).PairWithQrAsync(PairingQr.Create(), null, cts.Token));
    }

    [Fact]
    public async Task Code_pairing_finds_the_address_by_itself()
    {
        var cli = new FakeAdbCli()
            .On("mdns services", Header + "adb-1A2B3C4D-x7Yz9Q\t_adb-tls-pairing._tcp\t192.168.1.23:37199")
            .On("pair", "Successfully paired to 192.168.1.23:37199 [guid=adb-1A2B3C4D-x7Yz9Q]");
        var r = await new WifiSetup(cli, Fast).PairWithCodeAsync(" 123 456 ", null, CancellationToken.None);
        Assert.True(r.Ok);
        Assert.Contains("pair 192.168.1.23:37199 123456", cli.Calls);
    }

    [Fact]
    public async Task Code_pairing_explains_missing_or_ambiguous_phones()
    {
        var none = new FakeAdbCli().On("mdns services", Header);
        var r = await new WifiSetup(none, Fast).PairWithCodeAsync("123456", "", CancellationToken.None);
        Assert.False(r.Ok);
        Assert.Contains("Couldn't find a phone", r.Message);

        var two = new FakeAdbCli().On("mdns services", Header +
            "adb-AAA-111111\t_adb-tls-pairing._tcp\t192.168.1.23:37199\nadb-BBB-222222\t_adb-tls-pairing._tcp\t192.168.1.24:37200");
        r = await new WifiSetup(two, Fast).PairWithCodeAsync("123456", null, CancellationToken.None);
        Assert.Contains("More than one phone", r.Message);

        r = await new WifiSetup(two, Fast).PairWithCodeAsync("12345", null, CancellationToken.None);
        Assert.Contains("6-digit", r.Message);
    }

    [Fact]
    public async Task After_pairing_connects_to_the_phones_advertised_address()
    {
        var cli = new FakeAdbCli()
            .On("mdns services", Header, Header + "adb-1A2B3C4D-x7Yz9Q\t_adb-tls-connect._tcp\t192.168.1.23:41235")
            .On("connect", "connected to 192.168.1.23:41235");
        var r = await new WifiSetup(cli, Fast).ConnectAfterPairingAsync("1A2B3C4D", () => Task.FromResult(false), TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.True(r.Ok);
        Assert.Contains("connect 192.168.1.23:41235", cli.Calls);
    }

    [Fact]
    public async Task After_pairing_accepts_adbs_own_auto_connect()
    {
        var cli = new FakeAdbCli().On("mdns services", Header);
        var r = await new WifiSetup(cli, Fast).ConnectAfterPairingAsync("1A2B3C4D", () => Task.FromResult(true), TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.True(r.Ok);
        Assert.DoesNotContain(cli.Calls, c => c.StartsWith("connect"));
    }

    [Fact]
    public async Task Reconnect_prefers_the_advertised_port_and_falls_back_to_the_last_address()
    {
        var paired = new List<PairedPhone>
        {
            new() { Id = "1A2B3C4D", LastAddress = "192.168.1.23:39999" }, // old port; the advertised one wins
            new() { Id = "OTHER", LastAddress = "192.168.1.50:5555" },     // USB → WiFi phone, not advertising
        };
        var services = MdnsService.ParseList(Header + "adb-1A2B3C4D-x7Yz9Q\t_adb-tls-connect._tcp\t192.168.1.23:41235");
        Assert.Equal(["192.168.1.23:41235", "192.168.1.50:5555"], WifiSetup.ReconnectTargets(paired, services));

        var cli = new FakeAdbCli()
            .On("mdns services", Header + "adb-1A2B3C4D-x7Yz9Q\t_adb-tls-connect._tcp\t192.168.1.23:41235")
            .On("connect", "connected to 192.168.1.23:41235");
        var r = await new WifiSetup(cli, Fast).ReconnectAsync(paired, CancellationToken.None);
        Assert.True(r!.Ok);
        Assert.Equal("192.168.1.23:41235", r.Address);

        Assert.Null(await new WifiSetup(cli, Fast).ReconnectAsync([], CancellationToken.None));
    }

    [Fact]
    public async Task Usb_to_wifi_switches_port_then_connects()
    {
        var phone = new FakeDeviceClient();
        phone.ShellReplies["wlan0"] = "    inet 192.168.1.23/24 brd 192.168.1.255 scope global wlan0";
        var cli = new FakeAdbCli()
            .On("-s USB123 tcpip 5555", "restarting in TCP mode port: 5555")
            .On("connect", "cannot connect to 192.168.1.23:5555: actively refused (10061)", "connected to 192.168.1.23:5555");
        var r = await new WifiSetup(cli, Fast).SwitchUsbToWifiAsync(phone, "USB123", null, CancellationToken.None);
        Assert.True(r.Ok);
        Assert.Equal("192.168.1.23:5555", r.Address);
        Assert.Equal(2, cli.Calls.Count(c => c.StartsWith("connect"))); // retried while the phone's adb restarted
    }

    [Fact]
    public async Task Usb_to_wifi_explains_a_phone_without_wifi()
    {
        var r = await new WifiSetup(new FakeAdbCli(), Fast).SwitchUsbToWifiAsync(new FakeDeviceClient(), "USB123", null, CancellationToken.None);
        Assert.False(r.Ok);
        Assert.Contains("doesn't seem to be on Wi-Fi", r.Message);
    }

    [Fact]
    public void Remembers_paired_phones_without_duplicates()
    {
        var s = new AppSettings();
        s.RememberPairedPhone("1A2B3C4D");
        s.RememberPairedPhone("1a2b3c4d", "Pixel 8", "192.168.1.23:41235");
        s.RememberPairedPhone("1A2B3C4D", null, null);
        var p = Assert.Single(s.PairedPhones);
        Assert.Equal("Pixel 8", p.Name);
        Assert.Equal("192.168.1.23:41235", p.LastAddress);
    }
}
