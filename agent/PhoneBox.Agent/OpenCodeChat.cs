using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// Chat with OpenCode over the background service's own local HTTP API — the same one the sessions widget reads
/// (see <see cref="OpenCodeServices"/> / <see cref="OpenCodeSessions"/>): POST /api/session/{id}/prompt queues the
/// text and returns once it is accepted; the reply is then watched by polling GET /api/session/{id}/message, which
/// carries the assistant's growing text parts, until the turn ends. The panel gets one JSON line per event:
/// delta (new text), done, or error. Only the native service of this machine is used; none running → empty
/// session list and a chat error line. Verified shapes: sessions come as {"data":[{id,title,time:{created,updated}}]},
/// messages newest-first with type "assistant" carrying content parts {type:"text",text} and a finish
/// (stop/length/content-filter/tool-calls/error) once the message is complete.
/// </summary>
internal static class OpenCodeChat
{
    /// <summary>The POST /api/opencode/chat body: {"sessionId":"...","text":"..."}.</summary>
    internal sealed record ChatBody(string? SessionId, string? Text);

    /// <summary>The prompt's length limit (about 16 KB), checked before any call to OpenCode.</summary>
    internal const int MaxPromptChars = 16_000;

    /// <summary>OpenCode session ids look like "ses_" plus alphanumerics; anything else is refused before a call.</summary>
    internal static bool IsSessionId(string id) =>
        id.Length > 4 && id.StartsWith("ses_", StringComparison.Ordinal)
        && id.AsSpan(4).ToArray().All(c => char.IsAsciiLetterOrDigit(c));

    /// <summary>One recent session for the panel's picker.</summary>
    internal sealed record SessionEntry(string Id, string Title, long Time);

    /// <summary>One message of a session for the live view: role ("user"/"assistant"), text, created ms.</summary>
    internal sealed record MessageEntry(string Id, string Role, string Text, long Time);

    private const int MaxSessions = 50;
    private const int PollMs = 500;            // how often the messages are re-read while a reply grows
    private const int SessionCheckMs = 5_000;  // how often the session itself is re-read before a first reply lands
    private static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(10);    // one poll request
    private static readonly TimeSpan StreamDeadline = TimeSpan.FromMinutes(15); // the whole stream, generous

    private static readonly HttpClient Http = new() { Timeout = HttpTimeout };

    /// <summary>What the tests replace the transport with (null = the real handler): set before the first call,
    /// restored after it.</summary>
    internal static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? TestSend;

    /// <summary>Every send goes through here: the test transport when one is set, else the real handler.</summary>
    private static Task<HttpResponseMessage> Send(HttpRequestMessage req, CancellationToken ct)
    {
        var send = TestSend;
        return send is not null ? send(req, ct) : Http.SendAsync(req, ct);
    }

    static OpenCodeChat()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("PhoneBox/" + AppPaths.Version);
    }

    /// <summary>The local OpenCode service (Basic auth "opencode:{password}"), or null when none is running.</summary>
    private static OpenCodeApprovals.ServiceInfo? Service()
    {
        var path = OpenCodeApprovals.ServicePath();
        return path is null ? null : OpenCodeApprovals.ReadService(path);
    }

    private static HttpRequestMessage Authed(HttpMethod method, string url, OpenCodeApprovals.ServiceInfo service, string? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"opencode:{service.Password}")));
        if (body is not null)
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return request;
    }

    /// <summary>The recent sessions of the local OpenCode service, newest first: id, title ("" when none), updated ms.
    /// No service, a hung service, or a bad answer → empty list.</summary>
    internal static async Task<List<SessionEntry>> SessionsAsync(CancellationToken ct = default)
    {
        var service = Service();
        if (service is null) return [];
        try
        {
            using var request = Authed(HttpMethod.Get, service.Url + "/api/session?limit=" + MaxSessions, service);
            using var res = await Send(request, ct);
            if (!res.IsSuccessStatusCode) return [];
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return [];

            var list = new List<SessionEntry>();
            foreach (var e in data.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                var id = Str(e, "id");
                if (id is null) continue;
                var time = Obj(e, "time");
                var updated = time is { } t ? Long(t, "updated") ?? Long(t, "created") ?? 0 : 0;
                list.Add(new SessionEntry(id, Str(e, "title")?.Trim() ?? "", updated));
            }
            return [.. list.OrderByDescending(s => s.Time).Take(MaxSessions)];
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException)
        {
            return []; // the service hung or answered badly: nothing to show
        }
    }

    /// <summary>The session's recent messages, oldest first: role, text and created ms — the live view's history
    /// (what was typed here shows as "user", the replies as "assistant"). Text-only messages; tool noise skipped.</summary>
    internal static async Task<List<MessageEntry>> MessagesAsync(string sessionId, CancellationToken ct = default)
    {
        var service = Service();
        if (service is null || sessionId.Trim().Length == 0) return [];
        var sid = Uri.EscapeDataString(sessionId.Trim());
        try
        {
            using var request = Authed(HttpMethod.Get, $"{service.Url}/api/session/{sid}/message?limit=50", service);
            using var res = await Send(request, ct);
            if (!res.IsSuccessStatusCode) return [];
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return [];

            var list = new List<MessageEntry>();
            foreach (var m in data.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.Object) continue;
                var role = Str(m, "type");
                if (role is not ("user" or "assistant")) continue;
                var text = TextOf(m);
                if (text.Trim().Length == 0) continue;
                var created = Obj(m, "time") is { } t ? Long(t, "created") ?? 0 : 0;
                list.Add(new MessageEntry(Str(m, "id") ?? "", role, text, created));
            }
            list.Sort((a, b) => a.Time.CompareTo(b.Time));
            return list;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException)
        {
            return []; // the service hung or answered badly: nothing to show
        }
    }

    /// <summary>One JSON line per event, flushed as it is written (NDJSON).</summary>
    private static async Task Emit(HttpContext ctx, string type, string? text = null, string? message = null, CancellationToken ct = default)
    {
        object payload = type switch
        {
            "delta" => (object)new { type, text },
            "error" => new { type, message },
            _ => new { type },
        };
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(payload) + "\n", ct);
        await ctx.Response.Body.FlushAsync(ct);
    }

    /// <summary>An error line carrying a short code the panel translates (no Spanish text from the agent).</summary>
    internal static Task EmitError(HttpContext ctx, string code, CancellationToken ct = default) =>
        ctx.Response.WriteAsync(JsonSerializer.Serialize(new { type = "error", code }) + "\n", ct);

    /// <summary>GET /api/opencode/sessions: the recent sessions, or an off answer naming the switch — with
    /// OpenCode.Sessions off nothing is asked of OpenCode. Titles blank out unless ShareSessionTitles is on.</summary>
    internal static async Task SessionsRoute(HttpContext ctx, ConfigStore cfg, CancellationToken ct)
    {
        var oc = cfg.Get().OpenCode;
        if (oc.Sessions != true) { await WriteJson(ctx, new { sessions = Array.Empty<SessionEntry>(), off = true }, ct); return; }
        var list = await SessionsAsync(ct);
        if (oc.ShareSessionTitles != true) list = [.. list.Select(s => s with { Title = "" })];
        await WriteJson(ctx, new { sessions = list }, ct);
    }

    /// <summary>GET /api/opencode/messages?sessionId=…: the session's history, or an off answer naming the switch —
    /// with ShareConversation off nothing is asked of OpenCode.</summary>
    internal static async Task MessagesRoute(HttpContext ctx, string? sessionId, ConfigStore cfg, CancellationToken ct)
    {
        if (cfg.Get().OpenCode.ShareConversation != true)
        { await WriteJson(ctx, new { messages = Array.Empty<MessageEntry>(), off = true }, ct); return; }
        await WriteJson(ctx, new { messages = await MessagesAsync(sessionId ?? "", ct) }, ct);
    }

    /// <summary>POST /api/opencode/chat: one turn, streamed as NDJSON. The Chat switch is checked first (off → a
    /// chat-off line, nothing asked); then the id and length are refused before any call, and the id must be one
    /// the agent lists.</summary>
    internal static async Task ChatRoute(HttpContext ctx, ConfigStore cfg, CancellationToken ct)
    {
        if (cfg.Get().OpenCode.Chat != true) { await EmitError(ctx, "chat-off", ct); return; }
        ChatBody? body = null;
        if (ctx.Request.HasJsonContentType())
        {
            try { body = await ctx.Request.ReadFromJsonAsync<ChatBody>(ct); }
            catch (Exception ex) when (ex is BadHttpRequestException or JsonException) { } // malformed body: the stream says so
        }
        var sid = (body?.SessionId ?? "").Trim();
        var text = (body?.Text ?? "").Trim();
        if (sid.Length == 0 || text.Length == 0) { await EmitError(ctx, "missing", ct); return; }
        if (text.Length > MaxPromptChars) { await EmitError(ctx, "too-long", ct); return; }
        if (!IsSessionId(sid)) { await EmitError(ctx, "bad-id", ct); return; }
        var listed = await SessionsAsync(ct);
        if (!listed.Any(s => s.Id == sid)) { await EmitError(ctx, "no-session", ct); return; }
        await StreamAsync(ctx, sid, text, ct, () => cfg.Get().OpenCode.Chat == true);
    }

    private static Task WriteJson(HttpContext ctx, object payload, CancellationToken ct)
    {
        ctx.Response.ContentType = "application/json";
        // the app's own HTTP JSON settings (camelCase), so the panel reads the same shapes it always has
        return ctx.Response.WriteAsync(JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)), ct);
    }

    /// <summary>
    /// One turn: queue the prompt, then stream the reply as NDJSON lines (delta/done/error) until the turn ends,
    /// fails, or the generous deadline passes. The panel going away ends the stream silently.
    /// </summary>
    internal static async Task StreamAsync(HttpContext ctx, string sessionId, string text, CancellationToken ct, Func<bool>? chatOn = null)
    {
        ctx.Response.ContentType = "application/x-ndjson";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";

        var service = Service();
        if (service is null) { await EmitError(ctx, "no-service", ct); return; }
        if (sessionId.Trim().Length == 0 || text.Trim().Length == 0)
        { await EmitError(ctx, "missing", ct); return; }

        var sid = Uri.EscapeDataString(sessionId.Trim());
        var sentMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        try
        {
            using var request = Authed(HttpMethod.Post, $"{service.Url}/api/session/{sid}/prompt",
                service, JsonSerializer.Serialize(new { text }));
            using var res = await Send(request, ct);
            if (res.StatusCode == HttpStatusCode.NotFound) { await EmitError(ctx, "not-found", ct); return; }
            if (!res.IsSuccessStatusCode) { await EmitError(ctx, "http", ct); return; }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException)
        {
            await EmitError(ctx, "send-fail", ct);
            return;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(StreamDeadline);
        var emitted = new Dictionary<string, int>(); // message id → chars already sent
        var finished = false;
        var failures = 0;
        long nextSessionCheck = sentMs + SessionCheckMs;

        while (!deadline.IsCancellationRequested)
        {
            // the owner can turn the switch off mid-stream: delivery stops the moment it is off
            if (chatOn is not null && !chatOn()) { await EmitError(ctx, "chat-off", ct); return; }
            try
            {
                using var request = Authed(HttpMethod.Get, $"{service.Url}/api/session/{sid}/message?limit=20", service);
                using var res = await Send(request, deadline.Token);
                if (res.StatusCode == HttpStatusCode.NotFound) { await EmitError(ctx, "not-found", ct); return; }
                if (!res.IsSuccessStatusCode) throw new HttpRequestException($"OpenCode respondió {(int)res.StatusCode}");
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(deadline.Token));
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                {
                    // this turn's assistant messages, oldest first (a turn can carry several: text before each tool call)
                    var turn = new List<(string Id, long Created, string Text, string? Finish)>();
                    foreach (var m in data.EnumerateArray())
                    {
                        if (m.ValueKind != JsonValueKind.Object || !string.Equals(Str(m, "type"), "assistant", StringComparison.Ordinal)) continue;
                        var id = Str(m, "id");
                        if (id is null) continue;
                        var created = Obj(m, "time") is { } t ? Long(t, "created") ?? 0 : 0;
                        if (created < sentMs) continue; // an earlier turn's message, not this reply
                        turn.Add((id, created, TextOf(m), Str(m, "finish")));
                    }
                    turn.Sort((a, b) => a.Created.CompareTo(b.Created));
                    // the owner may have turned the switch off while the poll was in flight: stop before delivering
                    if (chatOn is not null && !chatOn()) { await EmitError(ctx, "chat-off", ct); return; }
                    foreach (var (id, _, textOfMessage, finish) in turn)
                    {
                        var seen = emitted.GetValueOrDefault(id);
                        if (textOfMessage.Length > seen)
                        {
                            await Emit(ctx, "delta", text: textOfMessage[seen..], ct: ct);
                            emitted[id] = textOfMessage.Length;
                        }
                        if (turn.Count > 0 && id == turn[^1].Id && finish is not null)
                        {
                            if (finish is "stop" or "length" or "content-filter") finished = true;
                            else if (finish == "error")
                            {
                                await EmitError(ctx, "assistant-error", ct);
                                return;
                            }
                            // "tool-calls": the turn continues with another assistant message; keep watching
                        }
                    }
                    if (turn.Count == 0 && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= nextSessionCheck)
                    {
                        // no reply message yet: the session itself tells whether the turn failed or ended without text
                        nextSessionCheck = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + SessionCheckMs;
                        using var srequest = Authed(HttpMethod.Get, $"{service.Url}/api/session/{sid}", service);
                        using var sres = await Send(srequest, deadline.Token);
                        if (sres.IsSuccessStatusCode)
                        {
                            using var sdoc = JsonDocument.Parse(await sres.Content.ReadAsStringAsync(deadline.Token));
                            if (sdoc.RootElement.ValueKind == JsonValueKind.Object
                                && sdoc.RootElement.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object)
                            {
                                if (string.Equals(Str(d, "outcome"), "failed", StringComparison.Ordinal))
                                { await EmitError(ctx, "session-failed", ct); return; }
                                if (Obj(d, "time") is { } t && Long(t, "idle") is long idle && idle >= sentMs) finished = true;
                            }
                        }
                    }
                }
                failures = 0;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { break; } // the deadline: the turn is still running
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }      // the panel went away
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException)
            {
                if (++failures >= 3) { await EmitError(ctx, "service-down", ct); return; }
            }

            if (finished) break;
            try { await Task.Delay(PollMs, deadline.Token); }
            catch (OperationCanceledException) { break; } // deadline or panel gone
        }

        if (finished) await Emit(ctx, "done", ct: ct);
        else if (!ct.IsCancellationRequested) await EmitError(ctx, "deadline", ct);
    }

    /// <summary>The text of an assistant message: its content parts of type "text", in order (reasoning and tools skipped).</summary>
    private static string TextOf(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("content", out var content)
            || content.ValueKind != JsonValueKind.Array) return "";
        var sb = new StringBuilder();
        foreach (var part in content.EnumerateArray())
            if (part.ValueKind == JsonValueKind.Object && string.Equals(Str(part, "type"), "text", StringComparison.Ordinal)
                && Str(part, "text") is { } t) sb.Append(t);
        return sb.ToString();
    }

    private static JsonElement? Obj(JsonElement e, string p) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Object ? v : null;

    private static string? Str(JsonElement e, string p) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? Long(JsonElement e, string p) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;
}
