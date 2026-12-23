using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// What a NAS widget gets for one server: its name and type (which picks the drawing), the connection's state (and only
/// the kind of an error), and what the server last said. Never the address, the user name, the key or the system serial.
/// </summary>
public sealed record TrueNasServerStatus(string Name, string Type, string State, string? ErrorKind, long? Updated,
    TrueNasInfo? Info, IReadOnlyList<TrueNasPool>? Pools, TrueNasPool? Boot, TrueNasLive? Live,
    IReadOnlyList<TrueNasAlert>? Alerts = null, IReadOnlyList<TrueNasDisk>? Disks = null, TrueNasAlertCount? AlertCount = null);

/// <summary>How many alerts need a look (WARNING and worse) and how many only inform: all of them, not just the ones listed.</summary>
public sealed record TrueNasAlertCount(int Look, int Notices);

/// <summary>
/// One alert from <c>alert.list</c> that is not dismissed: its level (INFO to EMERGENCY), its class, the text TrueNAS
/// shows and when it last occurred (unix ms).
/// </summary>
public sealed record TrueNasAlert(string Level, string? Klass, string? Text, long? At);

/// <summary>
/// One disk from <c>disk.query</c>: its device name, type, model, size and pool, and its temperature from the stored
/// <c>disktemp</c> graph (the last reading and the last hour's lowest and highest, in °C). Never its serial number or
/// identifier, and never a SMART query: reading the graph does not wake a sleeping disk.
/// </summary>
public sealed record TrueNasDisk(string Name, string? Type, string? Model, long? Size, string? Pool, double? Temp, double? Min, double? Max);

/// <summary>
/// The server from <c>system.info</c>: its name, version and uptime (as of <paramref name="UptimeAt"/>, unix ms, so the
/// phone counts on), the CPU model, the thread count and the load averages. The serial number and the license are left out.
/// </summary>
public sealed record TrueNasInfo(string? Hostname, string? Version, double? UptimeSec, long UptimeAt, string? Model, int? Cores, double[]? Load, double? Temp = null);

/// <summary>
/// One pool: its health, the space used out of the usable space (from its root dataset, as the TrueNAS web interface shows
/// it; the raw vdev size when the dataset is not readable), the data vdevs' layout, the error count and the last scan.
/// </summary>
public sealed record TrueNasPool(string Name, string? Status, bool? Healthy, bool? Warning, long? Used, long? Size,
    string? Layout, int? Vdevs, int? Disks, long? Errors, TrueNasScan? Scan);

/// <summary>The pool's last or running scrub or resilver; <paramref name="End"/> in unix ms, <paramref name="Percent"/> while it runs.</summary>
public sealed record TrueNasScan(string? Function, string? State, long? End, double? Percent, long? Errors);

/// <summary>The live figures from <c>reporting.realtime</c>: CPU use and temperature, memory and network rates in bytes per second.</summary>
public sealed record TrueNasLive(double? Cpu, double? CpuTemp, long? MemTotal, long? MemAvailable, long? Arc, long? Rx, long? Tx, long At);

/// <summary>The answer to Settings › TrueNAS › Test: whether the server took the key, its certificate's fingerprint, its name and version.</summary>
public sealed record TrueNasTestResult(bool Ok, string? ErrorKind, string? Fingerprint, string? Hostname, string? Version);

/// <summary>A failure with only its kind, for the phone and the settings page: an exception's text could name the address.</summary>
internal sealed class TrueNasFailure(string kind) : Exception(kind)
{
    public string Kind { get; } = kind;
}

/// <summary>
/// Turns the TrueNAS API's answers into what the widget shows. Pure, so the tests feed it saved answers. Every field is
/// optional: a value of the wrong type is left out, never guessed.
/// </summary>
internal static class TrueNasReport
{
    internal static TrueNasInfo? Info(JsonElement e, long now)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        double[]? load = e.TryGetProperty("loadavg", out var l) && l.ValueKind == JsonValueKind.Array
            ? l.EnumerateArray().Select(Num).Where(d => d is not null).Select(d => Math.Round(d!.Value, 2)).Take(3).ToArray()
            : null;
        return new TrueNasInfo(Text(e, "hostname", 64), Text(e, "version", 64), Num(e, "uptime_seconds") is { } up && up >= 0 ? Math.Round(up) : null,
            now, Text(e, "model", 80), Num(e, "cores") is { } c && c is > 0 and < 4096 ? (int)c : null, load is { Length: > 0 } ? load : null);
    }

    /// <summary>The pools from <c>pool.query</c>, with each one's used and available space from its root dataset when given.</summary>
    internal static List<TrueNasPool> Pools(JsonElement pools, JsonElement? datasets)
    {
        var space = new Dictionary<string, (long? Used, long? Available)>(StringComparer.Ordinal);
        if (datasets is { ValueKind: JsonValueKind.Array } ds)
            foreach (var d in ds.EnumerateArray())
                if (Text(d, "name", 256) is { } name && !name.Contains('/'))
                    space[name] = (Parsed(d, "used"), Parsed(d, "available"));
        var list = new List<TrueNasPool>();
        if (pools.ValueKind != JsonValueKind.Array) return list;
        foreach (var p in pools.EnumerateArray())
            if (Pool(p, space) is { } pool) list.Add(pool);
        return list;
    }

    internal static TrueNasPool? Pool(JsonElement p, IReadOnlyDictionary<string, (long? Used, long? Available)>? space = null)
    {
        if (p.ValueKind != JsonValueKind.Object || Text(p, "name", 128) is not { } name) return null;
        long? used = null, size = null;
        if (space is not null && space.TryGetValue(name, out var s) && s.Used is { } u && s.Available is { } a) (used, size) = (u, u + a);
        else (used, size) = (Long(p, "allocated"), Long(p, "size"));
        string? layout = null;
        int? vdevs = null, disks = null;
        long errors = 0;
        var anyErrors = false;
        if (p.TryGetProperty("topology", out var top) && top.ValueKind == JsonValueKind.Object)
        {
            foreach (var group in top.EnumerateObject())
            {
                if (group.Value.ValueKind != JsonValueKind.Array) continue;
                foreach (var v in group.Value.EnumerateArray())
                {
                    if (v.ValueKind != JsonValueKind.Object) continue;
                    CountErrors(v, 0, ref errors, ref anyErrors);
                    if (group.Name != "data") continue;
                    vdevs = (vdevs ?? 0) + 1;
                    var children = v.TryGetProperty("children", out var ch) && ch.ValueKind == JsonValueKind.Array ? ch.GetArrayLength() : 0;
                    disks = (disks ?? 0) + Math.Max(1, children);
                    layout ??= Text(v, "type", 16);
                }
            }
        }
        return new TrueNasPool(name, Text(p, "status", 16), Bool(p, "healthy"), Bool(p, "warning"), used, size, layout, vdevs, disks,
            anyErrors ? errors : null, Scan(p));
    }

    /// <summary>
    /// A vdev's read, write and checksum errors and its disks' (ZFS counts them where they happen, as <c>zpool status</c>
    /// shows them), down to a few levels.
    /// </summary>
    private static void CountErrors(JsonElement v, int depth, ref long errors, ref bool any)
    {
        if (v.ValueKind != JsonValueKind.Object || depth > 3) return;
        if (v.TryGetProperty("stats", out var st) && st.ValueKind == JsonValueKind.Object)
            foreach (var k in (ReadOnlySpan<string>)["read_errors", "write_errors", "checksum_errors"])
                if (Long(st, k) is { } n) { errors += n; any = true; }
        if (v.TryGetProperty("children", out var ch) && ch.ValueKind == JsonValueKind.Array)
            foreach (var c in ch.EnumerateArray()) CountErrors(c, depth + 1, ref errors, ref any);
    }

    private static TrueNasScan? Scan(JsonElement p)
    {
        if (!p.TryGetProperty("scan", out var s) || s.ValueKind != JsonValueKind.Object) return null;
        var state = Text(s, "state", 16);
        if (state is null) return null;
        return new TrueNasScan(Text(s, "function", 16), state, Date(s, "end_time"),
            state == "SCANNING" && Num(s, "percentage") is { } pc ? Math.Round(Math.Clamp(pc, 0, 100), 1) : null, Long(s, "errors"));
    }

    /// <summary>One <c>reporting.realtime</c> event's fields; the network is the sum of the interfaces whose link is up.</summary>
    internal static TrueNasLive? Live(JsonElement f, long now)
    {
        if (f.ValueKind != JsonValueKind.Object) return null;
        double? cpu = null, temp = null;
        if (f.TryGetProperty("cpu", out var c) && c.ValueKind == JsonValueKind.Object && c.TryGetProperty("cpu", out var all) && all.ValueKind == JsonValueKind.Object)
        {
            cpu = Num(all, "usage") is { } u ? Math.Round(Math.Clamp(u, 0, 100), 1) : null;
            temp = Num(all, "temp") is { } t && t is > -50 and < 200 ? Math.Round(t, 1) : null;
        }
        long? total = null, available = null, arc = null;
        if (f.TryGetProperty("memory", out var m) && m.ValueKind == JsonValueKind.Object)
        {
            total = Long(m, "physical_memory_total");
            available = Long(m, "physical_memory_available");
            arc = Long(m, "arc_size");
        }
        long? rx = null, tx = null;
        if (f.TryGetProperty("interfaces", out var ifs) && ifs.ValueKind == JsonValueKind.Object)
            foreach (var i in ifs.EnumerateObject())
            {
                if (i.Value.ValueKind != JsonValueKind.Object || Text(i.Value, "link_state", 32) is { } link && link != "LINK_STATE_UP") continue;
                if (Long(i.Value, "received_bytes_rate") is { } r) rx = (rx ?? 0) + r;
                if (Long(i.Value, "sent_bytes_rate") is { } s) tx = (tx ?? 0) + s;
            }
        return new TrueNasLive(cpu, temp, total, available, arc, rx, tx, now);
    }

    private static readonly string[] Levels = ["EMERGENCY", "ALERT", "CRITICAL", "ERROR", "WARNING", "NOTICE", "INFO"];

    /// <summary>The alerts from <c>alert.list</c> that are not dismissed, the most severe first, then the newest; at most 20.</summary>
    internal static List<TrueNasAlert> Alerts(JsonElement list) =>
        AllAlerts(list).OrderBy(a => Array.IndexOf(Levels, a.Level)).ThenByDescending(a => a.At ?? 0).Take(20).ToList();

    /// <summary>The counts for the overview, over every alert that is not dismissed: the list stops at 20.</summary>
    internal static TrueNasAlertCount AlertCount(JsonElement list)
    {
        var all = AllAlerts(list);
        var notices = all.Count(a => a.Level is "NOTICE" or "INFO");
        return new TrueNasAlertCount(all.Count - notices, notices);
    }

    private static List<TrueNasAlert> AllAlerts(JsonElement list)
    {
        var alerts = new List<TrueNasAlert>();
        if (list.ValueKind != JsonValueKind.Array) return alerts;
        foreach (var a in list.EnumerateArray())
        {
            if (a.ValueKind != JsonValueKind.Object || Bool(a, "dismissed") == true) continue;
            var level = Text(a, "level", 16) is { } l && Levels.Contains(l) ? l : "INFO";
            alerts.Add(new TrueNasAlert(level, Text(a, "klass", 64), Text(a, "formatted", 400) ?? Text(a, "text", 400),
                Date(a, "last_occurrence") ?? Date(a, "datetime")));
        }
        return alerts;
    }

    /// <summary>
    /// The disks from <c>disk.query</c> with the temperatures from <c>reporting.netdata_get_data</c> on the <c>disktemp</c>
    /// graph. The graph names a disk by its type, model and identifier, which ends with the disk's own identifier; that
    /// match is made here, so the identifier (which holds the serial number) never leaves the agent. At most 32 disks.
    /// </summary>
    internal static List<TrueNasDisk> Disks(JsonElement disks, JsonElement? temps)
    {
        var series = new List<(string Id, double? Temp, double? Min, double? Max)>();
        if (temps is { ValueKind: JsonValueKind.Array } ts)
            foreach (var g in ts.EnumerateArray())
            {
                if (g.ValueKind != JsonValueKind.Object || g.TryGetProperty("identifier", out var idEl) is false || idEl.ValueKind != JsonValueKind.String) continue;
                double? last = null;
                if (g.TryGetProperty("data", out var rows) && rows.ValueKind == JsonValueKind.Array)
                    foreach (var r in rows.EnumerateArray())
                        if (r.ValueKind == JsonValueKind.Array && r.GetArrayLength() > 1 && Num(r[1]) is { } v) last = v;
                double? Agg(string k) => g.TryGetProperty("aggregations", out var ag) && ag.ValueKind == JsonValueKind.Object
                    && ag.TryGetProperty(k, out var o) && o.ValueKind == JsonValueKind.Object ? Num(o, "temperature_value") : null;
                series.Add((idEl.GetString() ?? "", Temp(last), Temp(Agg("min")), Temp(Agg("max"))));
            }
        var list = new List<TrueNasDisk>();
        if (disks.ValueKind != JsonValueKind.Array) return list;
        foreach (var d in disks.EnumerateArray())
        {
            if ((Text(d, "devname", 32) ?? Text(d, "name", 32)) is not { } name) continue;
            var id = d.ValueKind == JsonValueKind.Object && d.TryGetProperty("identifier", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
            var t = string.IsNullOrEmpty(id) ? default : series.FirstOrDefault(s => s.Id.EndsWith(id, StringComparison.Ordinal));
            list.Add(new TrueNasDisk(name, Text(d, "type", 16), Text(d, "model", 64), Long(d, "size"), Text(d, "pool", 128), t.Temp, t.Min, t.Max));
        }
        return list.OrderBy(x => x.Pool is null).ThenBy(x => x.Pool, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Take(32).ToList();
    }

    private static double? Temp(double? c) => c is > -40 and < 150 ? Math.Round(c.Value, 1) : null;

    private static long? Parsed(JsonElement d, string name) =>
        d.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? Long(v, "parsed") : null;

    /// <summary>A date as the middleware sends it, <c>{"$date": ms}</c>.</summary>
    private static long? Date(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? Long(v, "$date") : null;

    internal static string? Text(JsonElement o, string name, int max)
    {
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) return null;
        var s = new string((v.GetString() ?? "").Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        return s.Length == 0 ? null : s.Length > max ? s[..max] : s;
    }

    private static bool? Bool(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) ? v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null } : null;

    private static double? Num(JsonElement o, string name) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) ? Num(v) : null;
    private static double? Num(JsonElement v) =>
        v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d) && Math.Abs(d) < 1e18 ? d : null;
    private static long? Long(JsonElement o, string name) => Num(o, name) is { } d && d >= 0 ? (long)d : null;
}

/// <summary>
/// One JSON-RPC 2.0 connection to a TrueNAS server's <c>/api/current</c>: requests are matched to answers by id, and
/// events (<c>collection_update</c>) go to <see cref="OnEvent"/>. The TLS handshake accepts only the pinned certificate,
/// and the connection goes only to a local address, so the key never leaves for anywhere else.
/// </summary>
internal sealed class TrueNasRpc : IAsyncDisposable
{
    /// <summary>The largest message read: a pool list with many disks stays far below it.</summary>
    internal const int MaxMessageBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(20);

    /// <summary>What the TLS handshake saw: the certificate's fingerprint, and whether it was refused for not being the pinned one.</summary>
    internal sealed class Trust
    {
        public volatile string? Seen;
        public volatile bool Rejected;
    }

    private readonly ClientWebSocket _ws;
    private readonly HttpMessageInvoker _invoker;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly Task _reading;
    private long _id;

    /// <summary>Called with each event's parameters (collection, fields), on the reading task.</summary>
    public Action<JsonElement>? OnEvent { get; set; }

    /// <summary>Completes when the connection is lost or closed.</summary>
    public Task Closed => _reading;

    private TrueNasRpc(ClientWebSocket ws, HttpMessageInvoker invoker)
    {
        _ws = ws;
        _invoker = invoker;
        _reading = Task.Run(ReadLoopAsync);
    }

    /// <summary>
    /// Opens the WebSocket to <c>wss://host:port/api/current</c>. Throws <see cref="TrueNasFailure"/> with a kind; the
    /// handshake refuses any certificate but the pinned one before anything is sent.
    /// </summary>
    internal static async Task<TrueNasRpc> ConnectAsync(TrueNasServer s, Func<string, CancellationToken, Task<IPAddress[]>> resolve, Trust trust, CancellationToken ct)
    {
        if (s.Fingerprint is not { } pin) throw new TrueNasFailure("config");
        var invoker = new HttpMessageInvoker(PinnedHandler(pin, resolve, trust));
        var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        ws.Options.SetRequestHeader("User-Agent", "PhoneBox/" + AppPaths.Version);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var host = s.Host!.Contains(':') ? $"[{s.Host}]" : s.Host;
        try
        {
            await ws.ConnectAsync(new Uri($"wss://{host}:{s.Port}/api/current"), invoker, timeout.Token);
        }
        catch (Exception e)
        {
            ws.Dispose();
            invoker.Dispose();
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            throw new TrueNasFailure(KindOf(e, trust, pin));
        }
        return new TrueNasRpc(ws, invoker);
    }

    /// <summary>
    /// The connection to a NAS: only to a local address (a name that resolves to none is refused before anything is sent),
    /// and only to the pinned certificate, which the TLS handshake checks before any request goes out. Shared by the
    /// TrueNAS WebSocket and the Unraid GraphQL reader.
    /// </summary>
    internal static SocketsHttpHandler PinnedHandler(string pin, Func<string, CancellationToken, Task<IPAddress[]>> resolve, Trust trust) => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(6),
        ConnectCallback = async (ctx, token) =>
        {
            // a name that resolves to no local address is refused before anything is sent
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
            // the pin is the only check: a NAS's own certificate names neither its address nor a known authority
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

    /// <summary>The kind of a failed connection; never its text, which names the address.</summary>
    internal static string KindOf(Exception e, Trust trust, string? pin)
    {
        if (trust.Rejected && trust.Seen is { } seen && seen != pin) return "pinChanged";
        if (Find<TrueNasFailure>(e) is { } f) return f.Kind;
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
        // the server answered the upgrade with a plain HTTP status: no TrueNAS API at this address and port
        if (Find<WebSocketException>(e) is { WebSocketErrorCode: WebSocketError.NotAWebSocket }) return "notTrueNas";
        if (Find<HttpRequestException>(e) is { StatusCode: not null }) return "notTrueNas";
        if (e is OperationCanceledException or TimeoutException || Find<TimeoutException>(e) is not null) return "timeout";
        return "other";
    }

    private static T? Find<T>(Exception? e) where T : Exception
    {
        for (; e is not null; e = e.InnerException) if (e is T t) return t;
        return null;
    }

    /// <summary>
    /// Logs in with the API key (<c>auth.login_ex</c>, API_KEY_PLAIN, without the user's details in the answer). A refused
    /// key is "auth", an expired one "expired".
    /// </summary>
    internal async Task LoginAsync(string username, string apiKey, CancellationToken ct)
    {
        var r = await CallAsync("auth.login_ex", [new Dictionary<string, object>
        {
            ["mechanism"] = "API_KEY_PLAIN", ["username"] = username, ["api_key"] = apiKey,
            ["login_options"] = new Dictionary<string, object> { ["user_info"] = false },
        }], ct);
        var type = r.ValueKind == JsonValueKind.Object ? TrueNasReport.Text(r, "response_type", 32) : null;
        if (type == "SUCCESS") return;
        throw new TrueNasFailure(type == "EXPIRED" ? "expired" : "auth");
    }

    /// <summary>Calls a method and answers its result, cloned. A JSON-RPC error becomes a <see cref="TrueNasFailure"/>.</summary>
    internal async Task<JsonElement> CallAsync(string method, object[] args, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _id);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, method, @params = args });
            await _send.WaitAsync(ct);
            try { await _ws.SendAsync(body, WebSocketMessageType.Text, true, ct); }
            finally { _send.Release(); }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(CallTimeout);
            try { return await tcs.Task.WaitAsync(timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TrueNasFailure("timeout"); }
        }
        catch (WebSocketException) { throw new TrueNasFailure("other"); }
        finally { _pending.TryRemove(id, out _); }
    }

    private async Task ReadLoopAsync()
    {
        var buffer = new byte[64 * 1024];
        var message = new MemoryStream();
        try
        {
            while (_ws.State == WebSocketState.Open && !_stop.IsCancellationRequested)
            {
                var r = await _ws.ReceiveAsync(buffer, _stop.Token);
                if (r.MessageType == WebSocketMessageType.Close) break;
                if (message.Length + r.Count > MaxMessageBytes) break; // not an answer worth reading: drop the connection
                message.Write(buffer, 0, r.Count);
                if (!r.EndOfMessage) continue;
                Dispatch(message.GetBuffer().AsSpan(0, (int)message.Length));
                // a big answer (a pool list, up to 8 MB) is not kept for the rest of the connection
                if (message.Capacity > 1024 * 1024) { message.Dispose(); message = new MemoryStream(); }
                else message.SetLength(0);
            }
        }
        catch (Exception) { /* the connection was lost or closed */ }
        finally
        {
            message.Dispose();
            foreach (var (_, tcs) in _pending) tcs.TrySetException(new TrueNasFailure("other"));
        }
    }

    private void Dispatch(ReadOnlySpan<byte> json)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json.ToArray()); }
        catch (JsonException) { return; }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt64(out var id))
            {
                if (!_pending.TryGetValue(id, out var tcs)) return;
                if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object) tcs.TrySetException(new TrueNasFailure(ErrorKind(err)));
                else if (root.TryGetProperty("result", out var result)) tcs.TrySetResult(result.Clone());
                else tcs.TrySetException(new TrueNasFailure("notTrueNas"));
                return;
            }
            if (root.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String && m.GetString() == "collection_update"
                && root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object)
            {
                try { OnEvent?.Invoke(p); } catch (Exception) { /* a bad event changes nothing */ }
            }
        }
    }

    /// <summary>
    /// The kind of a JSON-RPC error: a method the key's role may not call (EACCES) is "role", a session that is not logged in
    /// "auth", a method this version does not have "version"; anything else "other".
    /// </summary>
    internal static string ErrorKind(JsonElement err)
    {
        var code = err.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var n) ? n : 0;
        if (code == -32601) return "version";
        var errno = err.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object && d.TryGetProperty("error", out var e)
            && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var x) ? x : 0;
        return errno switch { 13 => "role", 207 => "auth", _ => "other" };
    }

    public async ValueTask DisposeAsync()
    {
        // say goodbye first: cancelling a pending receive aborts the WebSocket, and an aborted one sends no close frame
        if (_ws.State == WebSocketState.Open)
        {
            using var closing = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, closing.Token); } catch (Exception) { }
        }
        _stop.Cancel();
        try { await _reading.WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception) { }
        _ws.Dispose();
        _invoker.Dispose();
        _stop.Dispose();
        _send.Dispose();
    }
}

/// <summary>
/// The connections to the TrueNAS servers in the settings, each one only while a TrueNAS widget on an enabled page shows
/// it. Each logs in with the server's read-only key, reads <c>system.info</c>, the pools (with their root datasets' space)
/// and the boot pool every minute, and subscribes to <c>reporting.realtime</c> only while an overview shows the server; the
/// alerts and the disks while their views or an overview (which counts them) show it. It
/// calls nothing that changes the server, and never a method that reads a disk (<c>disk.temperatures</c> would wake a
/// sleeping drive). A failure is retried with a longer wait each time, and only the kind of an error is kept.
/// </summary>
public sealed class TrueNasMonitor(ConfigStore config, ILogger<TrueNasMonitor> log) : BackgroundService
{
    public const string WidgetType = "truenas";
    internal const string Off = "off", Connecting = "connecting", Connected = "connected", Error = "error";
    /// <summary>One Settings › Test at a time, for both server types.</summary>
    internal static readonly SemaphoreSlim TestGate = new(1, 1);

    /// <summary>The views a server's widgets show: each one adds its own reads. Docker is offered for Unraid servers only.</summary>
    [Flags]
    internal enum Views { None = 0, Overview = 1, Pools = 2, Alerts = 4, Disks = 8, Docker = 16 }

    /// <summary>The alerts are read for their view, and for the overview, which counts them.</summary>
    internal static bool ReadsAlerts(Views views) => (views & (Views.Alerts | Views.Overview)) != 0;

    /// <summary>The disks are read for their view, and for the overview and the pools, which show the hottest.</summary>
    internal static bool ReadsDisks(Views views) => (views & (Views.Disks | Views.Overview | Views.Pools)) != 0;

    /// <summary>How often the disks' temperatures are read: the graph gets a reading a minute, a disk warms slowly.</summary>
    internal TimeSpan DisksEvery { get; init; } = TimeSpan.FromMinutes(5);

    private sealed class Link
    {
        /// <summary>The server's address, port, user, key and pin this link uses; <see cref="Shows"/> the views it reads for.</summary>
        public required string Signature;
        public required Views Shows;
        public long DisksRead;
        public required CancellationTokenSource Stop;
        private readonly object _gate = new();
        private bool _ended;
        public void Cancel() { lock (_gate) if (!_ended) Stop.Cancel(); }
        public void End() { lock (_gate) { _ended = true; Stop.Dispose(); } }
        public volatile string State = Connecting;
        public volatile string? ErrorKind;
        public long Updated;
        public volatile TrueNasInfo? Info;
        public volatile IReadOnlyList<TrueNasPool>? Pools;
        public volatile TrueNasPool? Boot;
        public volatile TrueNasLive? Live;
        public volatile IReadOnlyList<TrueNasAlert>? Alerts;
        public volatile TrueNasAlertCount? AlertCount;
        public volatile IReadOnlyList<TrueNasDisk>? Disks;
    }

    private readonly ConcurrentDictionary<string, Link> _links = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>For tests: how often a shown server is read, the first wait after a failure, and how names resolve.</summary>
    internal TimeSpan PollEvery { get; init; } = TimeSpan.FromSeconds(60);
    internal TimeSpan FirstRetry { get; init; } = TimeSpan.FromSeconds(10);
    internal TimeSpan MaxRetry { get; init; } = TimeSpan.FromMinutes(5);
    internal TimeSpan ConfigCheck { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>A live figure older than this is left out: the subscription stopped sending.</summary>
    internal TimeSpan LiveStale { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>A Synology's live figures are read once a round (DSM pushes nothing), so their
    /// freshness window is the whole polling interval, not the WebSocket's 30 seconds.</summary>
    internal TimeSpan LiveStaleSynology { get; init; } = TimeSpan.FromSeconds(180);
    internal Func<string, CancellationToken, Task<IPAddress[]>> Resolve { get; init; } = Dns.GetHostAddressesAsync;

    /// <summary>The widget's answer: every server in the settings, in their order.</summary>
    public IReadOnlyList<TrueNasServerStatus> Snapshot() => Snapshot(config.Get().TrueNas);

    /// <summary>The widget's answer for <paramref name="cfg"/>, the configuration the caller also reads its switch from.</summary>
    public IReadOnlyList<TrueNasServerStatus> Snapshot(TrueNasConfig cfg) => cfg.Servers.Select(s => Status(cfg, s)).ToList();

    /// <summary>
    /// The answer of <c>/api/truenas</c>: every server in the settings, in their order, each from its type's reader. Each
    /// status carries its type, which picks the phone's drawing.
    /// </summary>
    public static IReadOnlyList<object> Snapshot(TrueNasConfig cfg, TrueNasMonitor truenas, UnraidMonitor unraid) =>
        cfg.Servers.Select(s => TrueNasConfig.CleanType(s.Type) == TrueNasConfig.UnraidType ? (object)unraid.Status(cfg, s) : truenas.Status(cfg, s)).ToList();

    /// <summary>One server's status, as this reader knows it.</summary>
    internal TrueNasServerStatus Status(TrueNasConfig cfg, TrueNasServer s)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var type = TrueNasConfig.CleanType(s.Type);
        var link = cfg.Enabled ? _links.GetValueOrDefault(s.Name!) : null;
        if (link is null) return new TrueNasServerStatus(s.Name!, type, Off, null, null, null, null, null, null);
        // the server's address or key changed and the old link isn't replaced yet: what it read is another server's
        if (link.Signature != Signature(s)) return new TrueNasServerStatus(s.Name!, type, Connecting, null, null, null, null, null, null);
        var at = Interlocked.Read(ref link.Updated);
        // a TrueNAS pushes its live figures a few seconds apart (stale after 30 s); Synology is read
        // once a round, so its figures stay valid for the whole interval (stale after 180 s)
        var stale = type == TrueNasConfig.SynologyType ? LiveStaleSynology.TotalMilliseconds : LiveStale.TotalMilliseconds;
        var live = link.Live is { } l && now - l.At <= stale ? l : null;
        return new TrueNasServerStatus(s.Name!, type, link.State, link.ErrorKind, at > 0 ? at : null, link.Info, link.Pools, link.Boot, live,
            link.Alerts, link.Disks, link.AlertCount);
    }

    /// <summary>
    /// The servers of <paramref name="type"/> a NAS widget on an enabled page (or in an enabled Smart Stack) shows, and the
    /// views that show each (the live feed only for an overview, the alerts for their view and the overview, the disks for theirs, the overview and the pools, Docker only
    /// for an Unraid server). A widget with no server name shows the first server. With no such widget, no server is
    /// connected.
    /// </summary>
    internal static Dictionary<string, (TrueNasServer Server, Views Views)> Shown(AgentConfig c, string type = TrueNasConfig.TrueNasType)
    {
        var shown = new Dictionary<string, (TrueNasServer, Views)>(StringComparer.OrdinalIgnoreCase);
        var servers = c.TrueNas.Servers;
        if (servers.Count == 0) return shown;
        foreach (var w in c.Widgets(enabledPagesOnly: true).Where(w => w.Type == WidgetType))
        {
            var want = (w.Str("server") ?? "").Trim();
            var s = want.Length == 0 ? servers[0] : servers.FirstOrDefault(x => string.Equals(x.Name, want, StringComparison.OrdinalIgnoreCase));
            // each reader speaks to the servers of its own kind: the Unraid reader an Unraid server,
            // the TrueNAS reader a TrueNAS or a Synology one (it runs both readers)
            if (s is null) continue;
            var unraid = TrueNasConfig.CleanType(s.Type) == TrueNasConfig.UnraidType;
            if (unraid != (type == TrueNasConfig.UnraidType)) continue;
            // as the phone draws it: anything it does not know (Docker on a TrueNAS server) is the overview,
            // and an alerts view on a Synology server too: its API has no alerts to read, so the view shows
            // the overview rather than an empty alerts list that would read like a permissions problem
            var synology = TrueNasConfig.CleanType(s.Type) == TrueNasConfig.SynologyType;
            var view = w.Str("show") switch
            {
                "pools" => Views.Pools,
                "disks" => Views.Disks,
                "alerts" when !synology => Views.Alerts,
                "docker" when type == TrueNasConfig.UnraidType => Views.Docker,
                _ => Views.Overview,
            };
            shown[s.Name!] = (s, view | (shown.TryGetValue(s.Name!, out var before) ? before.Item2 : Views.None));
        }
        return shown;
    }

    internal static string Signature(TrueNasServer s) => $"{TrueNasConfig.CleanType(s.Type)}|{s.Host}|{s.Port}|{s.Username}|{s.ApiKey}|{s.Fingerprint}";

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var all = config.Get();
                var wanted = all.TrueNas.Enabled ? Shown(all, TrueNasConfig.TrueNasType) : [];
                foreach (var (key, link) in _links)
                    // a changed server, or a view added or taken away (the live feed is asked for when connecting)
                    if (!wanted.TryGetValue(key, out var w) || Signature(w.Server) != link.Signature || w.Views != link.Shows)
                    {
                        link.Cancel();
                        _links.TryRemove(key, out _);
                    }
                foreach (var (key, (server, views)) in wanted)
                {
                    if (_links.ContainsKey(key)) continue;
                    var link = new Link { Signature = Signature(server), Shows = views, Stop = CancellationTokenSource.CreateLinkedTokenSource(ct) };
                    _links[key] = link;
                    var token = link.Stop.Token;
                    _ = Task.Run(async () =>
                    {
                        try { await RunAsync(server, link, token); }
                        finally { link.End(); }
                    }, CancellationToken.None);
                }
                await Task.Delay(ConfigCheck, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            foreach (var link in _links.Values) link.Cancel();
            _links.Clear();
        }
    }

    /// <summary>One server: connect, log in, read every minute until the connection drops; wait longer each time it fails.</summary>
    private async Task RunAsync(TrueNasServer s, Link link, CancellationToken ct)
    {
        if (TrueNasConfig.CleanType(s.Type) == TrueNasConfig.SynologyType) { await RunSynologyAsync(s, link, ct); return; }
        var live = link.Shows.HasFlag(Views.Overview);
        var wait = FirstRetry;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // never without a pin, a user and a key: the key goes only to the pinned certificate
                if (s.Fingerprint is null || s.Username is null || s.ApiKey is null) throw new TrueNasFailure("config");
                link.State = Connecting;
                var trust = new TrueNasRpc.Trust();
                await using var rpc = await TrueNasRpc.ConnectAsync(s, Resolve, trust, ct);
                await rpc.LoginAsync(s.Username, s.ApiKey, ct);
                if (live)
                {
                    rpc.OnEvent = p =>
                    {
                        if (TrueNasReport.Text(p, "collection", 64) == "reporting.realtime" && p.TryGetProperty("fields", out var f))
                            link.Live = TrueNasReport.Live(f, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    };
                    // a key whose role may not read the live figures still shows the rest
                    try { await rpc.CallAsync("core.subscribe", ["reporting.realtime"], ct); }
                    catch (TrueNasFailure f) when (Optional(f)) { rpc.OnEvent = null; }
                }
                var reported = link.ErrorKind is not null;
                while (!ct.IsCancellationRequested)
                {
                    await ReadAsync(rpc, link, DisksEvery, ct);
                    if (reported) { log.LogInformation("TrueNAS server {Name}: connected", s.Name); reported = false; }
                    link.ErrorKind = null;
                    link.State = Connected;
                    wait = FirstRetry;
                    var next = Task.Delay(PollEvery, ct);
                    if (await Task.WhenAny(next, rpc.Closed) == rpc.Closed) throw new TrueNasFailure("other");
                    await next;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                var kind = e is TrueNasFailure f ? f.Kind : "other";
                if (link.ErrorKind != kind) log.LogInformation("TrueNAS server {Name}: {Kind}", s.Name, kind); // never the address
                link.ErrorKind = kind;
                link.State = Error;
                link.Live = null;
                // a refused or expired key, a missing role or a changed certificate will not fix itself soon: wait long,
                // from the first failure on; anything else waits longer each time
                var lasting = kind is "auth" or "expired" or "role" or "pinChanged" or "config";
                try { await Task.Delay(lasting ? MaxRetry : wait, ct); } catch (OperationCanceledException) { return; }
                if (!lasting) wait = TimeSpan.FromMilliseconds(Math.Min(MaxRetry.TotalMilliseconds, wait.TotalMilliseconds * 2));
            }
        }
    }

    /// <summary>One Synology server: connect, log in, read every minute until the connection drops; wait longer each time it fails.</summary>
    private async Task RunSynologyAsync(TrueNasServer s, Link link, CancellationToken ct)
    {
        var wait = FirstRetry;
        var sessionRetries = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (s.Fingerprint is null || s.Username is null || s.ApiKey is null) throw new SynologyFailure("config");
                link.State = Connecting;
                var trust = new SynologyRpc.Trust();
                await using var rpc = await SynologyRpc.ConnectAsync(s, Resolve, trust, ct);
                var reported = link.ErrorKind is not null;
                while (!ct.IsCancellationRequested)
                {
                    await ReadSynologyAsync(rpc, link, ct);
                    if (reported) { log.LogInformation("Synology server {Name}: connected", s.Name); reported = false; }
                    link.ErrorKind = null;
                    link.State = Connected;
                    wait = FirstRetry;
                    sessionRetries = 0; // a read through: the session holds again
                    await Task.Delay(PollEvery, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (SynologyFailure f) when (f.Kind == "session" && sessionRetries < 3)
            {
                // a session DSM has closed ("session"): sign in again at once, as PRIVACY.md says;
                // a few rounds in a row means something else is wrong, and the backoff below takes over
                sessionRetries++;
                if (link.ErrorKind != "session") log.LogInformation("Synology server {Name}: session", s.Name);
            }
            catch (Exception e)
            {
                var kind = e is SynologyFailure f ? f.Kind : "other";
                if (link.ErrorKind != kind) log.LogInformation("Synology server {Name}: {Kind}", s.Name, kind);
                link.ErrorKind = kind;
                link.State = Error;
                link.Live = null;
                // a blocked address or account (DSM's 407 and 411) only locks harder if the agent
                // keeps signing in: the polling stops here until the operator steps in — disabling
                // the read, removing the widget or saving another account starts a fresh run
                if (kind == "blocked") return;
                // a refused, expired login, a changed certificate or a bad config will not fix itself soon
                var lasting = kind is "auth" or "expired" or "pinChanged" or "config";
                try { await Task.Delay(lasting ? MaxRetry : wait, ct); } catch (OperationCanceledException) { return; }
                if (!lasting) wait = TimeSpan.FromMilliseconds(Math.Min(MaxRetry.TotalMilliseconds, wait.TotalMilliseconds * 2));
            }
        }
    }

    /// <summary>
    /// One round of Synology reads: system info, utilization, and one storage reply that carries the
    /// volumes and the disks both (DSM lists the disks in it, not in an API of its own).
    /// </summary>
    private static async Task ReadSynologyAsync(SynologyRpc rpc, Link link, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // System info: SYNO.DSM.Info (its model, version and uptime; no host name in it)
        TrueNasInfo? info = null;
        try
        {
            info = SynologyReport.Info(await rpc.CallAsync("SYNO.DSM.Info", 2, "getinfo", "/webapi/entry.cgi", null, ct), now);
            link.Info = info;
        }
        catch (SynologyFailure f) when (Optional(f)) { link.Info = null; }

        // Utilization: SYNO.Core.System.Utilization (its temperature is the machine's, in SYNO.DSM.Info).
        // Version 1: DSM 7.4.1 answers error 104 to version 2 (and 7.2 takes both), and the reply's
        // shape is the same, so the older version works for every DSM
        try
        {
            var util = await rpc.CallAsync("SYNO.Core.System.Utilization", 1, "get", "/webapi/entry.cgi", null, ct);
            var live = SynologyReport.Live(util, now);
            // the utilization says nothing of the temperature; the info reply just did
            link.Live = live is null ? null : live with { CpuTemp = info?.Temp ?? live.CpuTemp };
        }
        catch (SynologyFailure f) when (Optional(f)) { link.Live = null; }

        // Storage: SYNO.Storage.CGI.Storage load_info, the volumes and the disks in one reply.
        // A disks view only asks for them to be shown: the same reply already carries both, so the
        // pools and the disks go up together, and a pools-only round reads nothing extra
        try
        {
            var storage = await rpc.CallAsync("SYNO.Storage.CGI.Storage", 1, "load_info", "/webapi/entry.cgi", null, ct);
            var (pools, disks) = SynologyReport.Storage(storage);
            link.Pools = pools.Count > 0 ? pools : null;
            link.Disks = disks.Count > 0 && (link.Shows.HasFlag(Views.Disks) || link.Shows.HasFlag(Views.Overview)) ? disks : null;
        }
        catch (SynologyFailure f) when (Optional(f)) { link.Pools = null; link.Disks = null; }

        Interlocked.Exchange(ref link.Updated, now);
    }

    /// <summary>
    /// The disks and the last hour of their <c>disktemp</c> graph, which smartd fills in on its own schedule. Never
    /// <c>disk.temperatures</c> or another SMART query: those can wake a sleeping disk.
    /// </summary>
    private static async Task<List<TrueNasDisk>> ReadDisksAsync(TrueNasRpc rpc, CancellationToken ct)
    {
        var disks = await rpc.CallAsync("disk.query", [
            Array.Empty<object>(),
            new Dictionary<string, object>
            {
                ["extra"] = new Dictionary<string, object> { ["pools"] = true },
                ["select"] = new[] { "name", "devname", "identifier", "type", "model", "size", "pool" },
            },
        ], ct);
        JsonElement? temps = null;
        try
        {
            var graphs = await rpc.CallAsync("reporting.netdata_graphs", [], ct);
            var ids = graphs.ValueKind == JsonValueKind.Array
                ? graphs.EnumerateArray().Where(g => TrueNasReport.Text(g, "name", 32) == "disktemp")
                    .SelectMany(g => g.TryGetProperty("identifiers", out var i) && i.ValueKind == JsonValueKind.Array ? i.EnumerateArray() : Enumerable.Empty<JsonElement>())
                    .Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString()!).Take(32).ToArray()
                : [];
            if (ids.Length > 0)
                temps = await rpc.CallAsync("reporting.netdata_get_data", [
                    ids.Select(id => new Dictionary<string, object> { ["name"] = "disktemp", ["identifier"] = id }).ToArray(),
                    new Dictionary<string, object> { ["unit"] = "HOUR" },
                ], ct);
        }
        catch (TrueNasFailure f) when (Optional(f)) { /* the disks show without a temperature */ }
        return TrueNasReport.Disks(disks, temps);
    }

    /// <summary>
    /// An optional read that may be left out: one the key's role may not make or this version does not have. A lost
    /// connection, a timeout or a login is not: it fails the round, which is then retried.
    /// </summary>
    private static bool Optional(Exception e) => e switch
    {
        TrueNasFailure f => f.Kind is "role" or "version",
        SynologyFailure f => f.Kind is "role" or "version",
        _ => false,
    };

    /// <summary>
    /// One round of reads: the system, the pools with their root datasets' space, and the boot pool; the alerts when an
    /// alerts view shows the server; the disks and their stored temperatures when a disks view does, every
    /// <paramref name="disksEvery"/>. A read the key's role may not make leaves that view empty; the rest still shows.
    /// </summary>
    private static async Task ReadAsync(TrueNasRpc rpc, Link link, TimeSpan disksEvery, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var info = await rpc.CallAsync("system.info", [], ct);
        var pools = await rpc.CallAsync("pool.query", [], ct);
        var names = pools.ValueKind == JsonValueKind.Array
            ? pools.EnumerateArray().Select(p => TrueNasReport.Text(p, "name", 128)).OfType<string>().ToArray()
            : [];
        JsonElement? datasets = null;
        if (names.Length > 0)
        {
            // only the pools' root datasets and only their space: no children, no other property
            try
            {
                datasets = await rpc.CallAsync("pool.dataset.query", [
                    new object[] { new object[] { "name", "in", names } },
                    new Dictionary<string, object> { ["extra"] = new Dictionary<string, object> { ["retrieve_children"] = false, ["properties"] = new[] { "used", "available" } } },
                ], ct);
            }
            catch (TrueNasFailure f) when (Optional(f)) { /* the vdevs' raw size then stands in */ }
        }
        TrueNasPool? boot = null;
        try { boot = TrueNasReport.Pool(await rpc.CallAsync("boot.get_state", [], ct)); }
        catch (TrueNasFailure f) when (Optional(f)) { /* a key whose role may not read it sees no boot pool; the rest still shows */ }
        if (ReadsAlerts(link.Shows))
        {
            try
            {
                var alerts = await rpc.CallAsync("alert.list", [], ct);
                link.Alerts = TrueNasReport.Alerts(alerts);
                link.AlertCount = TrueNasReport.AlertCount(alerts);
            }
            catch (TrueNasFailure f) when (Optional(f)) { link.Alerts = null; link.AlertCount = null; }
        }
        if (ReadsDisks(link.Shows) && now - Interlocked.Read(ref link.DisksRead) >= disksEvery.TotalMilliseconds)
        {
            try { link.Disks = await ReadDisksAsync(rpc, ct); }
            catch (TrueNasFailure f) when (Optional(f)) { link.Disks = null; }
            Interlocked.Exchange(ref link.DisksRead, now);
        }
        link.Info = TrueNasReport.Info(info, now);
        link.Pools = TrueNasReport.Pools(pools, datasets);
        link.Boot = boot;
        Interlocked.Exchange(ref link.Updated, now);
    }

    /// <summary>
    /// Settings › Test with what the page sent: the saved key stands in for one left out (only with the saved pin). A server
    /// the settings would drop is answered without a connection: notLocal for an address off the local network, config for
    /// anything else.
    /// </summary>
    internal static Task<TrueNasTestResult> TestTypedAsync(TrueNasServer sent, TrueNasConfig stored, CancellationToken ct,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null) =>
        TrueNasConfig.ForTest(sent, stored) is { } s
            ? TrueNasConfig.CleanType(s.Type) == TrueNasConfig.UnraidType ? UnraidMonitor.TestAsync(s, ct, resolve) : TestAsync(s, ct, resolve)
            : Task.FromResult(new TrueNasTestResult(false, TrueNasConfig.IsPublicLiteral(sent.Host) ? "notLocal" : "config", null, null, null));

    /// <summary>
    /// Settings › Test. A server with no pin yet: only the TLS handshake, to read the certificate for the page to show and
    /// pin; the key goes on the next Test, to that certificate only. With a pin: another certificate is refused before
    /// anything is sent ("pinChanged", with its fingerprint, which the page pins only when the user says so); else the key
    /// logs in and <c>system.info</c> answers the server's name and version.
    /// </summary>
    internal static async Task<TrueNasTestResult> TestAsync(TrueNasServer? s, CancellationToken ct, Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        if (s is null) return new(false, "config", null, null, null);
        if (TrueNasConfig.CleanType(s.Type) == TrueNasConfig.SynologyType) return await TestSynologyAsync(s, ct, resolve);
        resolve ??= Dns.GetHostAddressesAsync;
        await TestGate.WaitAsync(ct);
        try
        {
            if (s.Fingerprint is null) return await ReadPinAsync(s, resolve, ct);
            // no key to send (none typed, or a saved one that had no pin): the page asks for it, TrueNAS refused nothing
            if (s.Username is null || s.ApiKey is null) return new(false, "config", null, null, null);
            var trust = new TrueNasRpc.Trust();
            try
            {
                await using var rpc = await TrueNasRpc.ConnectAsync(s, resolve, trust, ct);
                await rpc.LoginAsync(s.Username, s.ApiKey, ct);
                // logged in, but no system report: not the API this widget reads
                if (TrueNasReport.Info(await rpc.CallAsync("system.info", [], ct), 0) is not { } info) return new(false, "notTrueNas", null, null, null);
                return new(true, null, trust.Seen, info.Hostname, info.Version);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (TrueNasFailure f) { return new(false, f.Kind, f.Kind == "pinChanged" ? trust.Seen : null, null, null); }
            catch (Exception e) { return new(false, TrueNasRpc.KindOf(e, trust, s.Fingerprint), null, null, null); }
        }
        finally { TestGate.Release(); }
    }

    /// <summary>
    /// The first Test of a server with no pin, of any type: the TLS handshake only, to each local address in turn as the
    /// pinned connection does, to read the certificate for the page to show and pin. Nothing is sent.
    /// </summary>
    internal static async Task<TrueNasTestResult> ReadPinAsync(TrueNasServer s, Func<string, CancellationToken, Task<IPAddress[]>> resolve, CancellationToken ct)
    {
        try
        {
            var local = await KlipperMonitor.LocalAddressesAsync(s.Host!, resolve, ct);
            for (var i = 0; ; i++)
            {
                try { return new(false, "unpinned", await BambuMonitor.ReadCertificateAsync(local[i].ToString(), s.Port, ct), null, null); }
                catch (MqttFailure) when (i < local.Count - 1) { }
            }
        }
        catch (KlipperMonitor.NotLocalException) { return new(false, "notLocal", null, null, null); }
        catch (SocketException) { return new(false, "dns", null, null, null); }
        catch (MqttFailure f) { return new(false, f.Kind, null, null, null); }
    }

    /// <summary>
    /// Settings › Test for a Synology server. A server with no pin yet: only the TLS handshake, to read the certificate
    /// for the page to show and pin; the key goes on the next Test, to that certificate only. With a pin: another
    /// certificate is refused before anything is sent ("pinChanged", with its fingerprint); else the key logs in and
    /// <c>SYNO.DSM.Info</c> answers the server's name and version.
    /// </summary>
    internal static async Task<TrueNasTestResult> TestSynologyAsync(TrueNasServer? s, CancellationToken ct, Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        if (s is null) return new(false, "config", null, null, null);
        resolve ??= Dns.GetHostAddressesAsync;
        await TestGate.WaitAsync(ct);
        try
        {
            if (s.Fingerprint is null) return await ReadPinAsync(s, resolve, ct);
            if (s.Username is null || s.ApiKey is null) return new(false, "config", null, null, null);
            var trust = new SynologyRpc.Trust();
            try
            {
                await using var rpc = await SynologyRpc.ConnectAsync(s, resolve, trust, ct);
                var info = SynologyReport.Info(await rpc.CallAsync("SYNO.DSM.Info", 2, "getinfo", "/webapi/entry.cgi", null, ct), 0);
                if (info is null) return new(false, "notTrueNas", null, null, null);
                return new(true, null, trust.Seen, info.Hostname, info.Version);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (SynologyFailure f) { return new(false, f.Kind, f.Kind == "pinChanged" ? trust.Seen : null, null, null); }
            catch (Exception e) { return new(false, SynologyRpc.KindOf(e, trust, s.Fingerprint), null, null, null); }
        }
        finally { TestGate.Release(); }
    }
}
