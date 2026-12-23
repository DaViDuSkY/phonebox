using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// A failure with only its kind, for the phone and the settings page: an exception's text could name the address.
/// </summary>
internal sealed class SynologyFailure(string kind) : Exception(kind)
{
    public string Kind { get; } = kind;
}

/// <summary>
/// The answer from Settings › TrueNAS › Test for a Synology server: whether the server took the key, its certificate's
/// fingerprint, its name and version.
/// </summary>
/// <param name="Ok">Whether the test succeeded.</param>
/// <param name="ErrorKind">The kind of error, or null on success.</param>
/// <param name="Fingerprint">The certificate's SHA-256 fingerprint, or null.</param>
/// <param name="Hostname">The server's hostname, or null.</param>
/// <param name="Version">The DSM version string, or null.</param>
public sealed record SynologyTestResult(bool Ok, string? ErrorKind, string? Fingerprint, string? Hostname, string? Version);

/// <summary>
/// One HTTP REST connection to a Synology DSM server's <c>/webapi/</c>: login with a password to get a SID, then call API
/// methods with it. The TLS handshake accepts only the pinned certificate, and the connection goes only to a local address,
/// so the password never leaves for anywhere else.
/// </summary>
internal sealed class SynologyRpc : IAsyncDisposable
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(20);

    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string _sid;
    private readonly Trust _trust;
    private readonly string _pin;
    private bool _disposed;

    private SynologyRpc(HttpClient http, string baseUrl, string sid, Trust trust, string pin)
    {
        _http = http;
        _baseUrl = baseUrl;
        _sid = sid;
        _trust = trust;
        _pin = pin;
    }

    /// <summary>
    /// What the TLS handshake saw: the certificate's fingerprint, and whether it was refused for not being the pinned one.
    /// </summary>
    internal sealed class Trust
    {
        public volatile string? Seen;
        public volatile bool Rejected;
    }

    /// <summary>
    /// Logs in to the Synology DSM API. Throws <see cref="SynologyFailure"/> with a kind; the handshake refuses any
    /// certificate but the pinned one before anything is sent.
    /// </summary>
    internal static async Task<SynologyRpc> ConnectAsync(TrueNasServer s, Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        Trust trust, CancellationToken ct)
    {
        if (s.Fingerprint is not { } pin) throw new SynologyFailure("config");
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(6),
            ConnectCallback = async (ctx, token) =>
            {
                var local = await KlipperMonitor.LocalAddressesAsync(ctx.DnsEndPoint.Host, resolve, token);
                for (var i = 0; ; i++)
                {
                    var socket = new Socket(local[i].AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(local[i], ctx.DnsEndPoint.Port), token);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (SocketException) when (i < local.Count - 1) { socket.Dispose(); }
                    catch { socket.Dispose(); throw; }
                }
            },
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    if (certificate is null) return false;
                    var seen = Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())).ToLowerInvariant();
                    trust.Seen = seen;
                    var ok = CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(seen), Encoding.ASCII.GetBytes(pin));
                    if (!ok) trust.Rejected = true;
                    return ok;
                },
            },
        };
        var http = new HttpClient(handler) { Timeout = CallTimeout, MaxResponseContentBufferSize = KlipperMonitor.MaxBodyBytes };
        // the agent's version, as PRIVACY.md discloses (the TrueNAS connection sends it on its WebSocket too)
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PhoneBox/" + AppPaths.Version);
        var host = s.Host!.Contains(':') ? $"[{s.Host}]" : s.Host;
        var baseUrl = $"https://{host}:{s.Port}";

        try
        {
            // Step 1: login to get SID. As a POST form: DSM takes the same fields, but a URL keeps
            // the password where a server or proxy log can read it, a body does not
            var loginBody = new Dictionary<string, string>
            {
                ["api"] = "SYNO.API.Auth",
                ["version"] = "6",
                ["method"] = "login",
                ["account"] = s.Username ?? "",
                ["passwd"] = s.ApiKey ?? "",
                ["format"] = "sid",
            };
            using var loginContent = new FormUrlEncodedContent(loginBody);
            using var loginCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            loginCts.CancelAfter(TimeSpan.FromSeconds(10));
            var loginResp = await http.PostAsync($"{baseUrl}/webapi/auth.cgi", loginContent, loginCts.Token);
            var loginText = await loginResp.Content.ReadAsStringAsync(ct);
            using var loginDoc = JsonDocument.Parse(loginText);
            var loginRoot = loginDoc.RootElement;

            if (!loginRoot.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True || !success.GetBoolean())
            {
                var errCode = loginRoot.TryGetProperty("error", out var err) && err.TryGetProperty("code", out var code) ? code.GetInt32() : 0;
                http.Dispose();
                throw errCode switch
                {
                    // a wrong account or password, a disabled or guest one
                    400 => new SynologyFailure("auth"),
                    401 => new SynologyFailure("auth"),
                    // permission denied for the account (2FA setup, no rights): the texts say "role"
                    402 => new SynologyFailure("role"),
                    // a blocked address or account (too many tries): trying again soon only locks it harder
                    407 or 411 => new SynologyFailure("blocked"),
                    // a password the server has expired
                    408 or 409 or 410 => new SynologyFailure("expired"),
                    // two-step sign-in or a code asked for: this sign-in cannot finish
                    403 or 404 or 406 => new SynologyFailure("auth"),
                    _ => new SynologyFailure("auth"),
                };
            }

            var sid = loginRoot.GetProperty("data").GetProperty("sid").GetString()!;
            return new SynologyRpc(http, baseUrl, sid, trust, pin);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            http.Dispose();
            throw new SynologyFailure("timeout");
        }
        catch (SynologyFailure) { http.Dispose(); throw; }
        catch (HttpRequestException e) when (e.StatusCode is not null)
        {
            http.Dispose();
            throw new SynologyFailure("notTrueNas");
        }
        catch (Exception e)
        {
            http.Dispose();
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            throw new SynologyFailure(KindOf(e, trust, pin));
        }
    }

    /// <summary>
    /// Calls a Synology DSM API method and returns the result element. The SID and the fields go as a
    /// POST form, like the login: a query would put the SID where a server or proxy log can read it.
    /// </summary>
    internal async Task<JsonElement> CallAsync(string api, int version, string method, string path, Dictionary<string, string>? extraParams, CancellationToken ct)
    {
        var fields = new Dictionary<string, string>
        {
            ["api"] = api,
            ["version"] = version.ToString(),
            ["method"] = method,
            ["_sid"] = _sid,
        };
        if (extraParams is not null)
            foreach (var (k, v) in extraParams)
                fields[k] = v;

        try
        {
            using var content = new FormUrlEncodedContent(fields);
            var resp = await _http.PostAsync($"{_baseUrl}{path}", content, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (!root.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True || !success.GetBoolean())
            {
                var errCode = root.TryGetProperty("error", out var err) && err.TryGetProperty("code", out var code) ? code.GetInt32() : 0;
                throw errCode switch
                {
                    // a session gone: the next round logs in again (DSM's session codes, per its Web API guide)
                    106 or 107 or 119 => new SynologyFailure("session"),
                    105 => new SynologyFailure("role"),   // no permission for this API on the logged-in account
                    102 or 104 => new SynologyFailure("version"),   // the API or the version asked does not exist
                    _ => new SynologyFailure("other"),
                };
            }

            return root.GetProperty("data").Clone();
        }
        catch (SynologyFailure) { throw; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new SynologyFailure("timeout"); }
        catch (HttpRequestException)
        {
            // a handshake refused mid-session (the certificate changed) is a pin change, not just "other"
            if (_trust.Rejected && _trust.Seen is { } seen && seen != _pin) throw new SynologyFailure("pinChanged");
            throw new SynologyFailure("other");
        }
    }

    /// <summary>The kind of a failed connection; never its text, which names the address.</summary>
    internal static string KindOf(Exception e, Trust trust, string? pin)
    {
        if (trust.Rejected && trust.Seen is { } seen && seen != pin) return "pinChanged";
        if (Find<SynologyFailure>(e) is { } f) return f.Kind;
        if (Find<KlipperMonitor.NotLocalException>(e) is not null) return "notLocal";
        if (Find<AuthenticationException>(e) is not null) return "tls";
        if (Find<SocketException>(e) is { } s)
            return s.SocketErrorCode switch
            {
                SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData => "dns",
                SocketError.ConnectionRefused => "refused",
                SocketError.TimedOut or SocketError.HostUnreachable or SocketError.NetworkUnreachable => "timeout",
                _ => "other",
            };
        if (e is OperationCanceledException or TimeoutException || Find<TimeoutException>(e) is not null) return "timeout";
        return "other";
    }

    private static T? Find<T>(Exception? e) where T : Exception
    {
        for (; e is not null; e = e.InnerException) if (e is T t) return t;
        return null;
    }

    /// <summary>Logs out and disposes the HTTP client.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            // logout: best-effort, as a POST form like every call (the SID out of the URL's logs)
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["api"] = "SYNO.API.Auth", ["version"] = "6", ["method"] = "logout", ["_sid"] = _sid,
            });
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await _http.PostAsync($"{_baseUrl}/webapi/auth.cgi", content, cts.Token); } catch { /* best-effort */ }
        }
        finally
        {
            _http.Dispose();
        }
    }
}

/// <summary>
/// Turns the Synology DSM API's answers into what the widget shows. Pure, so the tests feed it saved answers.
/// The shapes are the real devices' (as recorded in py-synologydsm-api's tests): a utilization's memory in
/// kilobytes, its network an array with a "total" device, a volume's space an object of strings, and the
/// disks inside the storage reply. Every field is optional: a value of the wrong type is left out, never guessed.
/// </summary>
internal static class SynologyReport
{
    /// <summary>Parse system info from SYNO.DSM.Info: no host name in it (the model stands in),
    /// the version, and the machine's temperature (nowhere else in the DSM's replies).</summary>
    internal static TrueNasInfo? Info(JsonElement e, long now)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        var model = Text(e, "model", 80);
        var version = Text(e, "version_string", 64) ?? Text(e, "version", 64);
        if (model is null && version is null) return null;
        var uptime = e.TryGetProperty("uptime", out var up) && up.ValueKind == JsonValueKind.Number && up.TryGetDouble(out var s) && s >= 0
            ? Math.Round(s) : (double?)null;
        double? temp = null;
        if (e.TryGetProperty("temperature", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetDouble(out var tv) && tv is > -50 and < 200)
            temp = Math.Round(tv, 1);
        return new TrueNasInfo(null, version, uptime, now, model, null, null, temp);
    }

    /// <summary>Parse live utilization from SYNO.Core.System.Utilization.</summary>
    internal static TrueNasLive? Live(JsonElement e, long now)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        double? cpu = null;
        if (e.TryGetProperty("cpu", out var cpuEl) && cpuEl.ValueKind == JsonValueKind.Object)
        {
            // DSM sends no total: the whole CPU's load is the system's, the user's and the rest's, added up
            cpu = SumLoads(cpuEl, "system_load", "user_load", "other_load");
        }
        long? memTotal = null, memAvailable = null;
        if (e.TryGetProperty("memory", out var memEl) && memEl.ValueKind == JsonValueKind.Object)
        {
            // KB in, bytes out: total_real and avail_real are kilobytes (real_usage, a %, is not a size);
            // buffer and cached are also in KB and are reclaimable, so they add to the available memory
            if (Kb(memEl, "total_real") is { } total) memTotal = total;
            if (Kb(memEl, "avail_real") is { } avail)
            {
                memAvailable = avail;
                if (Kb(memEl, "buffer") is { } buf) memAvailable += buf;
                if (Kb(memEl, "cached") is { } cache) memAvailable += cache;
            }
        }

        long? rx = null, tx = null;
        if (e.TryGetProperty("network", out var netEl) && netEl.ValueKind == JsonValueKind.Array)
        {
            // an array of devices; the one named "total" is the whole machine's
            foreach (var dev in netEl.EnumerateArray())
            {
                if (dev.ValueKind != JsonValueKind.Object || Text(dev, "device", 32) != "total") continue;
                if (dev.TryGetProperty("rx", out var rxEl) && rxEl.ValueKind == JsonValueKind.Number && rxEl.TryGetInt64(out var rxl))
                    rx = rxl;
                if (dev.TryGetProperty("tx", out var txEl) && txEl.ValueKind == JsonValueKind.Number && txEl.TryGetInt64(out var txl))
                    tx = txl;
                break;
            }
        }

        return new TrueNasLive(cpu, null, memTotal, memAvailable, null, rx, tx, now);
    }

    /// <summary>The loads that make up the whole CPU's, in %, added up; any of them may be missing.</summary>
    private static double? SumLoads(JsonElement cpu, params string[] names)
    {
        double sum = 0;
        var any = false;
        foreach (var name in names)
            if (cpu.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && d >= 0)
            {
                sum += d;
                any = true;
            }
        return any ? Math.Round(Math.Clamp(sum, 0, 100), 1) : null;
    }

    /// <summary>A size in kilobytes as bytes; a KB is 1024 bytes on a NAS as everywhere.</summary>
    private static long? Kb(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var kb) && kb >= 0 ? kb * 1024 : null;

    /// <summary>Parse volumes and disks from one SYNO.Storage.CGI.Storage load_info reply.</summary>
    internal static (List<TrueNasPool> Pools, List<TrueNasDisk> Disks) Storage(JsonElement e)
    {
        var pools = new List<TrueNasPool>();
        var disks = new List<TrueNasDisk>();
        if (e.ValueKind != JsonValueKind.Object) return (pools, disks);

        // the volumes: id "volume_1", status, and size { total, used } as strings of bytes
        if (e.TryGetProperty("volumes", out var volumes) && volumes.ValueKind == JsonValueKind.Array)
            foreach (var vol in volumes.EnumerateArray())
            {
                if (vol.ValueKind != JsonValueKind.Object) continue;
                var name = Text(vol, "id", 128) ?? Text(vol, "vol_name", 128);
                if (name is null) continue;
                // DSM's statuses mapped to what the widget knows: the widget reads any status but
                // "ONLINE" as trouble, so a healthy volume reports "ONLINE" and a degraded or repairing
                // one "DEGRADED". No status in the answer: health stays unknown (null), never a
                // healthy-looking guess; a status of another word is kept as DSM said it
                var status = Text(vol, "status", 16);
                var healthy = status == "normal" || status == "healthy" ? (bool?)true
                    : status == "degraded" ? (bool?)false
                    : null;
                var warning = status == "degraded" || status == "repairing" ? (bool?)true : null;
                var widgetStatus = status is null ? null : healthy is true ? "ONLINE" : healthy is false ? "DEGRADED" : status;
                var size = vol.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Object
                    ? (Used: StringBytes(sz, "used"), Total: StringBytes(sz, "total"))
                    : (Used: null, Total: null);
                pools.Add(new TrueNasPool(name, widgetStatus, healthy, warning, size.Used, size.Total, Layout(vol), null, null, null, null));
            }

        // the disks, in the same reply: name, diskType, size_total as a string, temp, status
        if (e.TryGetProperty("disks", out var diskEls) && diskEls.ValueKind == JsonValueKind.Array)
            foreach (var d in diskEls.EnumerateArray())
            {
                if (d.ValueKind != JsonValueKind.Object) continue;
                var name = Text(d, "name", 32) ?? Text(d, "dev_name", 32) ?? Text(d, "id", 32);
                if (name is null) continue;
                var type = Text(d, "diskType", 16) ?? Text(d, "disk_type", 16);
                var model = Text(d, "model", 64);
                var size = StringBytes(d, "size_total") ?? Long(d, "size");
                double? temp = null;
                if (d.TryGetProperty("temp", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetDouble(out var tv))
                    temp = tv is > -40 and < 150 ? Math.Round(tv, 1) : null;
                disks.Add(new TrueNasDisk(name, type, model, size, null, temp, null, null));
            }

        return (pools, disks.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Take(32).ToList());
    }

    /// <summary>A number DSM sends as a string of bytes, as its volumes' and disks' sizes come.</summary>
    private static long? StringBytes(JsonElement o, string name)
    {
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(name, out var v)) return null;
        return v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var n) && n >= 0 ? n
            : v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var num) && num >= 0 ? num : null;
    }

    /// <summary>A volume's layout: the real one is the device type ("raid_5", "shr_…"); a volume
    /// spans the storage pool below it, so its own "raidType" just says "multiple". The device type
    /// keeps its prefix ("raid_5" → "RAID5", not "5") so the phone can show it as the server does.</summary>
    private static string? Layout(JsonElement vol)
    {
        var deviceType = Text(vol, "device_type", 24);
        return deviceType is null ? Text(vol, "raid_type", 16)
            : deviceType.StartsWith("raid_") ? "RAID" + deviceType["raid_".Length..].ToUpperInvariant()
            : deviceType.StartsWith("shr") ? "SHR"
            : deviceType.ToUpperInvariant();
    }

    internal static string? Text(JsonElement o, string name, int max)
    {
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) return null;
        var s = new string((v.GetString() ?? "").Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        return s.Length == 0 ? null : s.Length > max ? s[..max] : s;
    }

    private static long? Long(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n >= 0 ? n : null;
}
