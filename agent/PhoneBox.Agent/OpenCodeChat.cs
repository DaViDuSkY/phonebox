using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// Chat with OpenCode over the background service's own local HTTP API — the same one the sessions widget reads
/// (see <see cref="OpenCodeServices"/> / <see cref="OpenCodeSessions"/>). The phone only SENDS: POST
/// /api/opencode/chat queues the prompt and answers one JSON ({ok:true} or an error code); the reply is not streamed
/// here, it appears in the conversation view (OpenCodeConversation) on its next refresh. The session must be one the
/// session monitor lists, resolved through the same source the conversation reader uses. Only the native service of
/// this machine is used; none running → a chat error. Verified shape: the prompt POST returns once it is accepted.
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

    // No redirects, no proxy and a response size limit, like the conversation reader's client.
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 4 * 1024 * 1024
    };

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

    private static HttpRequestMessage Authed(HttpMethod method, string url, OpenCodeApprovals.ServiceInfo service, string? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"opencode:{service.Password}")));
        if (body is not null)
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return request;
    }

    private static Task WriteJson(HttpContext ctx, object payload, CancellationToken ct)
    {
        ctx.Response.ContentType = "application/json";
        // the app's own HTTP JSON settings (camelCase), so the panel reads the same shapes it always has
        return ctx.Response.WriteAsync(JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)), ct);
    }

    /// <summary>POST /api/opencode/chat: hand the prompt to OpenCode and answer {ok:true} or an error code. The Chat
    /// and Sessions switches are checked first (off → a code, nothing asked); the id and length are refused before any
    /// call, and the id must be one the session monitor lists (the same source the conversation reader uses).</summary>
    internal static async Task ChatRoute(HttpContext ctx, ConfigStore cfg,
        Func<string, bool, OpenCodeApprovals.ServiceInfo?> source, CancellationToken ct)
    {
        var oc = cfg.Get().OpenCode;
        if (oc.Chat != true) { await WriteJson(ctx, new { error = "chat-off" }, ct); return; }
        if (oc.Sessions != true) { await WriteJson(ctx, new { error = "no-session" }, ct); return; }
        ChatBody? body = null;
        if (ctx.Request.HasJsonContentType())
        {
            try { body = await ctx.Request.ReadFromJsonAsync<ChatBody>(ct); }
            catch (Exception ex) when (ex is BadHttpRequestException or JsonException) { } // malformed body: the answer says so
        }
        var sid = (body?.SessionId ?? "").Trim();
        var text = (body?.Text ?? "").Trim();
        if (sid.Length == 0 || text.Length == 0) { await WriteJson(ctx, new { error = "missing" }, ct); return; }
        if (text.Length > MaxPromptChars) { await WriteJson(ctx, new { error = "too-long" }, ct); return; }
        if (!IsSessionId(sid)) { await WriteJson(ctx, new { error = "bad-id" }, ct); return; }
        // the session must be one the monitor lists, resolved like the conversation reader (prefix included)
        var service = source("opencode:" + sid, oc.WatchWsl);
        if (service is null) { await WriteJson(ctx, new { error = "no-session" }, ct); return; }
        // the prompt rides to this machine's own service only: a non-loopback address is refused before anything is sent
        if (!OpenCodeApprovals.IsLoopbackService(service.Url)) { await WriteJson(ctx, new { error = "send-fail" }, ct); return; }
        await SendPrompt(ctx, service, sid, text, ct);
    }

    /// <summary>Queue the prompt and answer once it is accepted: {ok:true}, or a code for not-found / http / send-fail.</summary>
    private static async Task SendPrompt(HttpContext ctx, OpenCodeApprovals.ServiceInfo service, string sid, string text, CancellationToken ct)
    {
        var esc = Uri.EscapeDataString(sid);
        try
        {
            using var request = Authed(HttpMethod.Post, $"{service.Url}/api/session/{esc}/prompt",
                service, JsonSerializer.Serialize(new { text }));
            using var res = await Send(request, ct);
            if (res.StatusCode == HttpStatusCode.NotFound) { await WriteJson(ctx, new { error = "not-found" }, ct); return; }
            if (!res.IsSuccessStatusCode) { await WriteJson(ctx, new { error = "http" }, ct); return; }
            await WriteJson(ctx, new { ok = true }, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException)
        {
            await WriteJson(ctx, new { error = "send-fail" }, ct);
        }
    }
}
