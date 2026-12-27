using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace PhoneFiller.Core.Device;

/// <summary>A service a phone advertises on the local network while Wireless debugging is on (from `adb mdns services`).</summary>
/// <param name="Name">Instance name: "adb-&lt;ro.serialno&gt;-&lt;random&gt;", or the name from our QR code while QR pairing.</param>
/// <param name="Service">"_adb-tls-pairing._tcp" (pairing screen open) or "_adb-tls-connect._tcp" (ready to connect).</param>
/// <param name="Address">host:port</param>
public sealed record MdnsService(string Name, string Service, string Address)
{
    public bool IsPairing => Service.StartsWith("_adb-tls-pairing", StringComparison.OrdinalIgnoreCase);
    public bool IsConnect => Service.StartsWith("_adb-tls-connect", StringComparison.OrdinalIgnoreCase);

    /// <summary>The phone's ro.serialno (our hardware id), or null for names that don't carry one.</summary>
    public string? PhoneSerial => WifiNames.SerialFromServiceName(Name);

    public string Display => $"{Name}  ·  {Address}  ·  {(IsPairing ? "pairing" : "connect")}";

    /// <summary>
    /// Parses `adb mdns services`:
    /// <code>
    /// List of discovered mdns services
    /// adb-1A2B3C4D-x7Yz9Q	_adb-tls-connect._tcp	192.168.1.23:41235
    /// </code>
    /// </summary>
    public static IReadOnlyList<MdnsService> ParseList(string output)
    {
        var list = new List<MdnsService>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var p = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length >= 3 && p[1].StartsWith("_adb", StringComparison.Ordinal)) list.Add(new MdnsService(p[0], p[1], p[2]));
        }
        return list;
    }
}

public static class WifiNames
{
    /// <summary>
    /// "adb-1A2B3C4D-x7Yz9Q" (also with a "._adb-tls-connect._tcp" suffix, as adb names auto-connected phones) →
    /// "1A2B3C4D". The phone builds the name from ro.serialno, which Phone Filler also uses as the hardware id.
    /// </summary>
    public static string? SerialFromServiceName(string name)
    {
        var dot = name.IndexOf("._adb", StringComparison.OrdinalIgnoreCase);
        var n = dot >= 0 ? name[..dot] : name;
        if (!n.StartsWith("adb-", StringComparison.OrdinalIgnoreCase)) return null;
        var last = n.LastIndexOf('-');
        if (last <= 4) return null;
        var serial = n[4..last];
        return serial.Length == 0 || serial == "unidentified" ? null : serial;
    }

    /// <summary>"192.168.1.23 : 37199 " → "192.168.1.23:37199" (people copy these off the phone with stray spaces).</summary>
    public static string NormalizeAddress(string address) => Regex.Replace(address ?? "", @"\s+", "");

    /// <summary>The phone's WiFi IPv4 address from `ip -f inet addr show wlan0` ("inet 192.168.1.23/24 ...") or `ip route` ("... src 192.168.1.23").</summary>
    public static string? ParsePhoneIp(string output)
    {
        foreach (Match m in Regex.Matches(output ?? "", @"\b(?:inet|src)\s+(\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3})"))
        {
            var ip = m.Groups[1].Value;
            if (!ip.StartsWith("127.", StringComparison.Ordinal) && !ip.StartsWith("169.254.", StringComparison.Ordinal)) return ip;
        }
        return null;
    }
}

/// <summary>
/// The QR code Android's "Pair device with QR code" scanner expects: WIFI:T:ADB;S:&lt;service name&gt;;P:&lt;password&gt;;;
/// After scanning, the phone advertises a pairing service with that name; we then run `adb pair` with the password.
/// </summary>
public sealed record PairingQr(string ServiceName, string Password)
{
    public string Payload => $"WIFI:T:ADB;S:{ServiceName};P:{Password};;";

    public static PairingQr Create() => new("phonefiller-" + Random(8), Random(12));

    // Letters and digits only: no characters that would need escaping in the WIFI: format.
    private static string Random(int length)
    {
        const string chars = "abcdefghjkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        return string.Create(length, 0, (span, _) =>
        {
            for (var i = 0; i < span.Length; i++) span[i] = chars[RandomNumberGenerator.GetInt32(chars.Length)];
        });
    }
}

/// <param name="PhoneSerial">After pairing: the phone's ro.serialno, when adb reported it.</param>
/// <param name="Address">host:port that was paired with or connected to.</param>
public sealed record WifiResult(bool Ok, string Message, string? PhoneSerial = null, string? Address = null);

/// <summary>Turns adb's terse output into something a person can act on.</summary>
public static class AdbOutput
{
    private const string SameNetwork =
        "Check that the phone and this PC are on the same Wi-Fi network (guest networks and some mesh or \"client isolation\" settings block this).";

    /// <summary>`adb pair` output, e.g. "Successfully paired to 192.168.1.23:37199 [guid=adb-1A2B3C4D-x7Yz9Q]".</summary>
    public static WifiResult ParsePair(string output)
    {
        output ??= "";
        if (output.Contains("Successfully paired", StringComparison.OrdinalIgnoreCase))
        {
            var m = Regex.Match(output, @"guid=([^\]\s]+)");
            return new WifiResult(true, "Paired.", m.Success ? WifiNames.SerialFromServiceName(m.Groups[1].Value) : null);
        }
        if (Has(output, "Wrong password"))
            return new WifiResult(false, "Your phone didn't accept the pairing. If you typed a code, check it, because it changes each time the " +
                                         "pairing screen opens. Keep that screen open on the phone until pairing finishes.");
        if (Has(output, "timed out"))
            return new WifiResult(false, "The phone didn't answer in time. " + SameNetwork);
        if (IsUnreachable(output) || Has(output, "Unable to start pairing"))
            return new WifiResult(false, "Couldn't reach the phone. " + SameNetwork + " The pairing screen must still be open on the phone.");
        return new WifiResult(false, "Pairing didn't work: " + Clean(output));
    }

    /// <summary>`adb connect` output: "connected to X", "already connected to X", "failed to connect to ...", "failed to authenticate to ...".</summary>
    public static WifiResult ParseConnect(string output, string address)
    {
        output ??= "";
        var failed = Has(output, "fail") || Has(output, "cannot") || Has(output, "unable") || Has(output, "timed out") || Has(output, "error");
        if (!failed && Has(output, "connected to"))
            return new WifiResult(true, "Connected.", Address: address);
        if (Has(output, "authenticate"))
            return new WifiResult(false, "The phone isn't paired with this PC (or the pairing was removed on the phone). Pair it first in step 2.");
        if (Has(output, "refused") || Has(output, "10061"))
            return new WifiResult(false, $"The phone isn't accepting connections at {address}. The port changes every time Wireless debugging is " +
                                         "turned on, so check the address at the top of the phone's Wireless debugging screen. Once the phone is " +
                                         "paired, Phone Filler finds the new port for you.");
        if (Has(output, "timed out") || IsUnreachable(output))
            return new WifiResult(false, $"Couldn't reach the phone at {address}. " + SameNetwork);
        return new WifiResult(false, "Couldn't connect: " + Clean(output));
    }

    private static bool IsUnreachable(string o) =>
        Has(o, "10060") || Has(o, "unreachable") || Has(o, "No route") || Has(o, "failed to connect") || Has(o, "could be made");

    private static bool Has(string s, string part) => s.Contains(part, StringComparison.OrdinalIgnoreCase);
    private static string Clean(string s) => s.Length == 0 ? "no response from adb" : s.Trim();
}

/// <summary>A phone that was used over WiFi before, so it can be reconnected without asking.</summary>
public sealed class PairedPhone
{
    /// <summary>Hardware id (ro.serialno), the same key as <see cref="Settings.AppSettings.Devices"/>.</summary>
    public string Id { get; set; } = "";
    public string? Name { get; set; }
    /// <summary>Last host:port it was connected at. Useful for USB → WiFi (port 5555, until the phone restarts).</summary>
    public string? LastAddress { get; set; }
}

/// <summary>The WiFi setup steps, built on adb.exe. UI-free and testable with a fake <see cref="IAdbCli"/>.</summary>
public sealed class WifiSetup(IAdbCli cli, TimeSpan? pollInterval = null)
{
    private readonly TimeSpan _poll = pollInterval ?? TimeSpan.FromSeconds(1.5);

    public const int UsbToWifiPort = 5555;

    /// <summary>Waits for the phone to scan <paramref name="qr"/> (it then advertises a pairing service with its name) and pairs.</summary>
    public async Task<WifiResult> PairWithQrAsync(PairingQr qr, IProgress<string>? status, CancellationToken ct)
    {
        status?.Report("Waiting for the phone to scan the code…");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var svc = (await cli.MdnsServicesAsync(ct)).FirstOrDefault(s => s.IsPairing && s.Name == qr.ServiceName);
            if (svc != null)
            {
                status?.Report("Phone found. Pairing…");
                var (_, output) = await cli.PairAsync(svc.Address, qr.Password, ct);
                return AdbOutput.ParsePair(output) with { Address = svc.Address };
            }
            await Task.Delay(_poll, ct);
        }
    }

    /// <summary>
    /// Pairs with the 6-digit code from "Pair device with pairing code". The address is optional: the phone advertises
    /// its pairing service while that screen is open, so it is looked up when left empty.
    /// </summary>
    public async Task<WifiResult> PairWithCodeAsync(string code, string? address, CancellationToken ct)
    {
        var digits = new string((code ?? "").Where(char.IsDigit).ToArray());
        if (digits.Length != 6) return new WifiResult(false, "Enter the 6-digit code shown on the phone.");

        var addr = WifiNames.NormalizeAddress(address ?? "");
        if (addr.Length == 0)
        {
            var pairing = (await cli.MdnsServicesAsync(ct)).Where(s => s.IsPairing && s.PhoneSerial != null).ToList();
            if (pairing.Count == 0)
                return new WifiResult(false, "Couldn't find a phone showing a pairing code. Keep \"Pair device with pairing code\" open on the " +
                                             "phone, and check that the phone and this PC are on the same Wi-Fi network. You can also type the IP address and port shown under the code.");
            if (pairing.Select(s => s.Address).Distinct().Count() > 1)
                return new WifiResult(false, "More than one phone is showing a pairing code. Type the IP address and port shown under the code on yours.");
            addr = pairing[0].Address;
        }
        var (_, output) = await cli.PairAsync(addr, digits, ct);
        return AdbOutput.ParsePair(output) with { Address = addr };
    }

    /// <summary>
    /// After pairing, the phone advertises its connect service (and adb often connects to it on its own). Waits for
    /// either, connecting if needed. <paramref name="isConnected"/> checks the adb device list.
    /// </summary>
    public async Task<WifiResult> ConnectAfterPairingAsync(string? phoneSerial, Func<Task<bool>> isConnected, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        WifiResult? last = null;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (await isConnected()) return new WifiResult(true, "Connected.");
            var services = (await cli.MdnsServicesAsync(ct)).Where(s => s.IsConnect).ToList();
            var svc = phoneSerial != null ? services.FirstOrDefault(s => s.PhoneSerial == phoneSerial)
                                          : services.Count == 1 ? services[0] : null;
            if (svc != null)
            {
                last = await ConnectAsync(svc.Address, ct);
                if (last.Ok) return last;
            }
            await Task.Delay(_poll, ct);
        }
        return last is { Ok: false } ? last with { Message = "Paired, but couldn't connect. " + last.Message }
            : new WifiResult(false, "Paired, but the phone hasn't connected yet. Check that Wireless debugging is still on. " +
                                    "Phone Filler will keep looking for it.");
    }

    public async Task<WifiResult> ConnectAsync(string address, CancellationToken ct)
    {
        var addr = WifiNames.NormalizeAddress(address);
        if (addr.Length == 0) return new WifiResult(false, "Enter the IP address and port shown at the top of the phone's Wireless debugging screen.");
        var (_, output) = await cli.ConnectAsync(addr, ct);
        return AdbOutput.ParseConnect(output, addr);
    }

    /// <summary>Where to look for phones used over WiFi before: their advertised connect service, else their last address.</summary>
    public static IReadOnlyList<string> ReconnectTargets(IEnumerable<PairedPhone> paired, IReadOnlyList<MdnsService> services)
    {
        var targets = new List<string>();
        foreach (var phone in paired)
        {
            var svc = services.FirstOrDefault(s => s.IsConnect && string.Equals(s.PhoneSerial, phone.Id, StringComparison.OrdinalIgnoreCase));
            if (svc != null) targets.Add(svc.Address);
            else if (!string.IsNullOrEmpty(phone.LastAddress)) targets.Add(phone.LastAddress);
        }
        return targets.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Tries to reconnect a phone used over WiFi before. Returns the successful result, or null.</summary>
    public async Task<WifiResult?> ReconnectAsync(IReadOnlyList<PairedPhone> paired, CancellationToken ct)
    {
        if (paired.Count == 0) return null;
        var services = await cli.MdnsServicesAsync(ct);
        foreach (var address in ReconnectTargets(paired, services))
        {
            var r = await ConnectAsync(address, ct);
            if (r.Ok) return r;
        }
        return null;
    }

    /// <summary>
    /// Switches a phone connected by USB to WiFi (adb tcpip 5555 + connect). Works on any Android version without
    /// pairing, until the phone restarts. <paramref name="device"/> is used read-only, to find the phone's WiFi address.
    /// </summary>
    public async Task<WifiResult> SwitchUsbToWifiAsync(IDeviceClient device, string usbSerial, IProgress<string>? status, CancellationToken ct)
    {
        status?.Report("Finding the phone's Wi-Fi address…");
        var ip = WifiNames.ParsePhoneIp(await device.ShellAsync(usbSerial, "ip -f inet addr show wlan0 2>/dev/null", ct))
                 ?? WifiNames.ParsePhoneIp(await device.ShellAsync(usbSerial, "ip route 2>/dev/null | grep wlan", ct));
        if (ip == null)
            return new WifiResult(false, "The phone doesn't seem to be on Wi-Fi. Connect it to the same Wi-Fi network as this PC, then try again.");

        status?.Report("Switching the phone to Wi-Fi…");
        var (_, output) = await cli.RunAsync(["-s", usbSerial, "tcpip", UsbToWifiPort.ToString()], ct, TimeSpan.FromSeconds(15));
        if (!output.Contains("restarting", StringComparison.OrdinalIgnoreCase))
            return new WifiResult(false, "The phone didn't switch to Wi-Fi: " + (output.Length == 0 ? "no response" : output));

        var address = $"{ip}:{UsbToWifiPort}";
        status?.Report($"Connecting to {address}…");
        WifiResult result = new(false, "");
        for (var attempt = 0; attempt < 8; attempt++)
        {
            await Task.Delay(_poll, ct); // the phone's adb restarts in WiFi mode first
            result = await ConnectAsync(address, ct);
            if (result.Ok) return result;
        }
        return result;
    }
}
