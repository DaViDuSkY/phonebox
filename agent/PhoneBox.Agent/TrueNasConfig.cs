using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace PhoneBox.Agent;

/// <summary>
/// One NAS server on the local network, read through its API. The agent logs in with an API key of a read-only user and
/// calls only methods that read; it never changes anything on the server. The address, the user name, the key and the pin
/// stay on this computer: the phone gets the name only.
/// </summary>
public sealed class TrueNasServer
{
    /// <summary>The name on the phone, and what a NAS widget's "Server" option matches.</summary>
    public string? Name { get; set; }
    /// <summary>
    /// The kind of server, which picks the reader and the phone's drawing: "truenas" or "unraid". A server saved before
    /// there was a choice, or with a value this version does not know, is a TrueNAS server, as it always was.
    /// </summary>
    public string? Type { get; set; }
    /// <summary>The server's IP address or host name on the local network.</summary>
    public string? Host { get; set; }
    /// <summary>The web interface's HTTPS port: the type's default (443, or 5001 for Synology) unless it was changed.</summary>
    [JsonConverter(typeof(TrueNasPortJsonConverter))]
    public int Port { get; set; }
    /// <summary>The NAS user the API key belongs to: a Synology server's login name (its password goes in the key).</summary>
    public string? Username { get; set; }
    /// <summary>The API key. Write-only: Settings gets "apiKeySet" instead.</summary>
    public string? ApiKey { get; set; }
    /// <summary>
    /// The SHA-256 fingerprint of the server's certificate. A NAS usually has its self-signed certificate,
    /// which no system trust store can vouch for, so it is pinned: Settings › Test reads it from the server once and fills
    /// it in. The agent never sends the key without one.
    /// </summary>
    public string? Fingerprint { get; set; }
}

/// <summary>
/// The NAS servers (Settings › General › NAS servers), each with its type. The section keeps its first name, "trueNas", so
/// the settings saved before there was a type load unchanged. Off by default.
/// </summary>
public sealed class TrueNasConfig
{
    /// <summary>A handful is plenty; every server shown is its own connection.</summary>
    public const int MaxServers = 4;
    public const int DefaultPort = 443;
    /// <summary>A Synology DSM server's web interface listens here (TrueNAS and Unraid on DefaultPort).</summary>
    public const int SynologyPort = 5001;
    /// <summary>The server types this version reads; the first one is the default.</summary>
    public const string TrueNasType = "truenas";
    public const string UnraidType = "unraid";
    /// <summary>A Synology DSM server, whose login credential is a password (CleanSecret's rules).</summary>
    public const string SynologyType = "synology";
    internal static readonly string[] Types = [TrueNasType, UnraidType, SynologyType];
    /// <summary>The longest server name kept.</summary>
    internal const int MaxName = 40;

    /// <summary>Only <c>true</c> turns it on; any other value a hand edit leaves turns it off.</summary>
    [JsonConverter(typeof(OptInBoolJsonConverter))]
    public bool Enabled { get; set; }
    public List<TrueNasServer> Servers { get; set; } = [];

    [JsonIgnore] public bool Configured => Enabled && Servers.Count > 0;

    internal static TrueNasConfig Normalized(TrueNasConfig? c)
    {
        c ??= new();
        var list = new List<TrueNasServer>();
        foreach (var s in c.Servers ?? [])
        {
            if (list.Count >= MaxServers) break;
            if (s is not null && Normalized(s) is { } n) list.Add(n);
        }
        // two servers with one name could not be told apart by a widget: the later one gets a number, within the name's
        // length, so the numbered name stays as it is on the next save. A number is never one another server already has
        // as its own name, or that server would be renamed in turn
        var reserved = new HashSet<string>(list.Select(n => n.Name ?? DefaultName(n.Type)), StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in list)
        {
            var stem = n.Name ?? DefaultName(n.Type);
            var name = stem;
            if (!names.Add(name))
                for (var i = 2; ; i++)
                {
                    var suffix = $" {i}";
                    name = stem[..Math.Min(stem.Length, MaxName - suffix.Length)].TrimEnd() + suffix;
                    if (!reserved.Contains(name) && names.Add(name)) break;
                }
            n.Name = name;
        }
        c.Servers = list;
        return c;
    }

    /// <summary>A usable server (an address on the local network), cleaned; null when it is not one.</summary>
    internal static TrueNasServer? Normalized(TrueNasServer s)
    {
        var host = MqttConfig.CleanHost(s.Host);
        // the server is on the local network: any other address is never one (a name is checked when it connects)
        if (host is null || (System.Net.IPAddress.TryParse(host, out var ip) && !KlipperConfig.IsLocal(ip))) return null;
        var type = CleanType(s.Type);
        return new TrueNasServer
        {
            Type = type,
            Name = Clean(s.Name, MaxName),
            Host = host,
            Port = s.Port is > 0 and <= 65535 ? s.Port : DefaultPortOf(type),
            // the credentials: a Synology user and password keep their characters, a TrueNAS or Unraid
            // user and key follow their own rules
            Username = type == UnraidType ? null : type == SynologyType ? CleanDsmUser(s.Username) : CleanUser(s.Username),
            ApiKey = type == SynologyType ? CleanSecret(s.ApiKey) : CleanKey(s.ApiKey),
            Fingerprint = MqttConfig.CleanFingerprint(s.Fingerprint),
        };
    }

    /// <summary>
    /// True for an address of Unraid's Strict mode (<c>&lt;ip&gt;.&lt;hash&gt;.myunraid.net</c>), which this version does not
    /// support yet: only the Yes mode, a self-signed certificate at the server's own address, which is pinned.
    /// </summary>
    internal static bool IsMyUnraid(string? host) =>
        host?.Trim().TrimEnd('.').EndsWith(".myunraid.net", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>A known server type, in lower case; anything else (none, a typo, a newer version's type) is TrueNAS.</summary>
    internal static string CleanType(string? text) =>
        Types.FirstOrDefault(t => string.Equals(t, text?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? TrueNasType;

    /// <summary>The name a server with none gets on the phone: its product's.</summary>
    internal static string DefaultName(string? type) =>
        CleanType(type) switch { UnraidType => "Unraid", SynologyType => "Synology", _ => "TrueNAS" };

    /// <summary>The HTTPS port a server of this kind starts at: Synology's DSM on 5001, the rest on 443.</summary>
    internal static int DefaultPortOf(string? type) =>
        CleanType(type) == SynologyType ? SynologyPort : DefaultPort;

    /// <summary>True for a typed IP address that is not on the local network (a name is checked when it connects).</summary>
    internal static bool IsPublicLiteral(string? host) => KlipperConfig.IsPublicLiteral(host);

    /// <summary>A local TrueNAS user name: letters, digits, '.', '_' and '-', as TrueNAS itself allows, up to 32.</summary>
    internal static string? CleanUser(string? text)
    {
        var u = (text ?? "").Trim();
        return u.Length is > 0 and <= 32 && u.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-') ? u : null;
    }

    /// <summary>
    /// A DSM account name: 1–64 characters, as DSM itself allows (its listed exclusions aside);
    /// unlike a TrueNAS user name it may hold any other printable character, and non-ASCII ones.
    /// </summary>
    internal static string? CleanDsmUser(string? text)
    {
        var u = (text ?? "").Trim();
        return u.Length is > 0 and <= 64 && !u.Any(ch => ch is ' ' or '"' or '\\' or ';' or '`' or '$' or '!' or '&' or '|' or '\'' or '*' or '<' or '>' or '?' or '(' or ')' or '[' or ']' or '{' or '}' || char.IsControl(ch)) ? u : null;
    }

    /// <summary>An API key as TrueNAS makes them ("&lt;id&gt;-&lt;64 characters&gt;"): printable ASCII without spaces, up to 256.</summary>
    internal static string? CleanKey(string? text)
    {
        var k = text?.Trim();
        return string.IsNullOrEmpty(k) || k.Length > 256 || k.Any(ch => ch is <= ' ' or > '~') ? null : k;
    }

    /// <summary>
    /// A DSM login credential: a password may hold any printable character, spaces inside it and
    /// non-ASCII letters included (DSM accepts them, and the value is sent URL-encoded), so nothing is
    /// trimmed away or rejected but control characters — the value sent as <c>passwd</c> is the one
    /// entered.
    /// </summary>
    internal static string? CleanSecret(string? text)
    {
        var s = text ?? "";
        return s.Length is > 0 and <= 256 && !s.Any(ch => char.IsControl(ch)) ? s : null;
    }

    private static string? Clean(string? text, int max)
    {
        var t = new string((text ?? "").Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        return t.Length == 0 ? null : t.Length > max ? t[..max].TrimEnd() : t; // a cut can end on a space
    }

    /// <summary>The settings page's copy: each server's "apiKeySet" instead of its key, as for the MQTT password.</summary>
    internal static void Redact(JsonObject config)
    {
        if (config["trueNas"]?["servers"] is not JsonArray servers) return;
        foreach (var node in servers)
        {
            if (node is not JsonObject s) continue;
            s["apiKeySet"] = s["apiKey"] is JsonValue v && v.TryGetValue<string>(out var key) && key.Length > 0;
            s.Remove("apiKey");
        }
    }

    /// <summary>
    /// A save that leaves a server's key out (the page never had it) keeps the stored one; "" clears it. The key stays only
    /// with the server it was saved for (the same type, address, port and user), so it never follows a changed address,
    /// nor goes to another kind of server at the same one.
    /// </summary>
    internal static bool KeepApiKeys(AgentConfig? proposed, TrueNasConfig stored)
    {
        if (proposed?.TrueNas?.Servers is not { } servers) return false;
        // a name that two proposed rows share (one renamed onto another) tells neither apart: neither gets a saved key
        var twice = servers.Where(s => s is not null).GroupBy(s => (s.Name ?? "").Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var kept = false;
        foreach (var s in servers)
            if (s is { ApiKey: null } && !twice.Contains((s.Name ?? "").Trim()) && Stored(s, stored)?.ApiKey is { } key) { s.ApiKey = key; kept = true; }
        return kept;
    }

    /// <summary>
    /// The settings to test: the key typed on the page, or the stored one for the same server. The stored key goes only
    /// where the stored pin goes: it is reused only for a saved server that has a pin, and the test then checks that pin,
    /// so a saved key is never sent to a certificate trusted on first use. A saved server without a pin needs its key typed
    /// again after its first Test (which only reads the certificate).
    /// </summary>
    internal static TrueNasServer? ForTest(TrueNasServer sent, TrueNasConfig stored)
    {
        var typed = sent.ApiKey is not null; // "" is a key removed on the page, not one left out
        var test = Normalized(sent);
        if (test is null || typed) return test;
        if (Stored(test, stored) is { ApiKey: { } key, Fingerprint: { } pin }) { test.ApiKey = key; test.Fingerprint = pin; }
        else test.ApiKey = null;
        return test;
    }

    private static TrueNasServer? Stored(TrueNasServer s, TrueNasConfig stored)
    {
        var type = CleanType(s.Type);
        var host = MqttConfig.CleanHost(s.Host);
        var port = s.Port is > 0 and <= 65535 ? s.Port : DefaultPortOf(type);
        var user = type == UnraidType ? null : type == SynologyType ? CleanDsmUser(s.Username) : CleanUser(s.Username);
        bool Same(TrueNasServer x) => x.Port == port && string.Equals(x.Host, host, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Username, user, StringComparison.Ordinal) && CleanType(x.Type) == type;
        // names are unique, so two rows at one address are told apart by theirs; the address must still match. A renamed
        // row keeps its key only when no other saved row has the same address, port and user: else it could take that
        // row's key (and its pin), so the key has to be entered again
        if (stored.Servers.FirstOrDefault(x => Same(x) && string.Equals(x.Name, s.Name, StringComparison.OrdinalIgnoreCase)) is { } named) return named;
        var same = stored.Servers.Where(Same).Take(2).ToList();
        return same.Count == 1 ? same[0] : null;
    }
}

/// <summary>
/// A server's port: a whole number is kept, and anything else (null, a string, a fraction) is not one at all — 0, which
/// Normalized turns into the type's default (443, or 5001 for Synology), never an exception that would cost the rest of
/// the settings file.
/// </summary>
internal sealed class TrueNasPortJsonConverter : JsonConverter<int>
{
    public override bool HandleNull => true;

    public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var n)) return n;
        reader.Skip();
        return 0; // not a port: Normalized makes one out of the server type's default
    }

    public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options) => writer.WriteNumberValue(value);
}
