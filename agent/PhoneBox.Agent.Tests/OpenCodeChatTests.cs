using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// OpenCode chat send: every switch gates the POST (an off answer names the switch, nothing is asked), the id and
/// the prompt length are refused before any call, an unlisted id is refused by the monitor's source, and a listed id
/// queues the prompt and answers {ok:true}. The route is driven directly with a fake source and a fake transport.
/// </summary>
public sealed class OpenCodeChatTests : IDisposable
{
    /// <summary>The fake OpenCode service: its prompt answer, optionally a thrown failure, and the prompt body it saw.</summary>
    private sealed class FakeOpenCode
    {
        public readonly List<string> Calls = [];
        public HttpResponseMessage Prompt = new(HttpStatusCode.OK);
        public Exception? Throw;
        public string? PromptBody;

        public Task<HttpResponseMessage> Handle(HttpRequestMessage req, CancellationToken ct)
        {
            lock (Calls) Calls.Add(req.Method.Method + " " + req.RequestUri!.AbsoluteUri);
            if (Throw is not null) throw Throw;
            PromptBody = req.Content is null ? null : new StreamReader(req.Content.ReadAsStream(), Encoding.UTF8).ReadToEnd();
            return Task.FromResult(Prompt);
        }
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("pb-opencode-chat-").FullName;
    private readonly string? _oldXdg = Environment.GetEnvironmentVariable("XDG_STATE_HOME");

    public OpenCodeChatTests()
    {
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", _dir);
        Directory.CreateDirectory(Path.Combine(_dir, "opencode"));
    }

    public void Dispose()
    {
        OpenCodeChat.TestSend = null;
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", _oldXdg);
        Directory.Delete(_dir, recursive: true);
    }

    private ConfigStore Config(bool sessions = false, bool chat = false)
    {
        var path = Path.Combine(_dir, "cfg-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(new { opencode = new { sessions, chat } }));
        return new ConfigStore(path);
    }

    private static DefaultHttpContext Context(string? json = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Response.Body = new MemoryStream();
        if (json is not null)
        {
            ctx.Request.ContentType = "application/json";
            ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        }
        return ctx;
    }

    private static string BodyOf(DefaultHttpContext ctx)
    {
        var ms = (MemoryStream)ctx.Response.Body;
        ms.Position = 0;
        using var reader = new StreamReader(ms, Encoding.UTF8, leaveOpen: true);
        return reader.ReadToEnd();
    }

    /// <summary>The monitor's source: a session is listed only when its prefixed id is in the set.</summary>
    private static Func<string, bool, OpenCodeApprovals.ServiceInfo?> Source(params string[] listed)
    {
        var svc = new OpenCodeApprovals.ServiceInfo("http://127.0.0.1:28894", "pw", "2.3.2");
        return (id, _) => listed.Contains(id) ? svc : null;
    }

    /// <summary>With the Chat switch off the route answers chat-off and asks OpenCode nothing.</summary>
    [Fact]
    public async Task Chat_off_names_the_switch_and_asks_nothing()
    {
        var fake = new FakeOpenCode();
        OpenCodeChat.TestSend = fake.Handle;
        var ctx = Context("""{"sessionId":"ses_1","text":"hi"}""");
        await OpenCodeChat.ChatRoute(ctx, Config(chat: false), Source("opencode:ses_1"), default);
        Assert.Contains("\"error\":\"chat-off\"", BodyOf(ctx));
        Assert.Empty(fake.Calls);
    }

    /// <summary>With OpenCode.Sessions off (chat on) the route answers no-session and asks nothing: the monitor lists nothing.</summary>
    [Fact]
    public async Task Sessions_off_names_the_switch_and_asks_nothing()
    {
        var fake = new FakeOpenCode();
        OpenCodeChat.TestSend = fake.Handle;
        var ctx = Context("""{"sessionId":"ses_1","text":"hi"}""");
        await OpenCodeChat.ChatRoute(ctx, Config(sessions: false, chat: true), Source("opencode:ses_1"), default);
        Assert.Contains("\"error\":\"no-session\"", BodyOf(ctx));
        Assert.Empty(fake.Calls);
    }

    /// <summary>A malformed id is refused before any call to OpenCode.</summary>
    [Fact]
    public async Task Bad_id_is_refused()
    {
        var fake = new FakeOpenCode();
        OpenCodeChat.TestSend = fake.Handle;
        var ctx = Context("""{"sessionId":"not-an-id","text":"hi"}""");
        await OpenCodeChat.ChatRoute(ctx, Config(sessions: true, chat: true), Source("opencode:ses_1"), default);
        Assert.Contains("\"error\":\"bad-id\"", BodyOf(ctx));
        Assert.Empty(fake.Calls);
    }

    /// <summary>An over-long prompt is refused before any call to OpenCode.</summary>
    [Fact]
    public async Task Too_long_is_refused()
    {
        var fake = new FakeOpenCode();
        OpenCodeChat.TestSend = fake.Handle;
        var ctx = Context(JsonSerializer.Serialize(new { sessionId = "ses_1", text = new string('x', OpenCodeChat.MaxPromptChars + 1) }));
        await OpenCodeChat.ChatRoute(ctx, Config(sessions: true, chat: true), Source("opencode:ses_1"), default);
        Assert.Contains("\"error\":\"too-long\"", BodyOf(ctx));
        Assert.Empty(fake.Calls);
    }

    /// <summary>An id the monitor does not list is refused by the source, nothing is asked of OpenCode.</summary>
    [Fact]
    public async Task Unlisted_id_is_refused()
    {
        var fake = new FakeOpenCode();
        OpenCodeChat.TestSend = fake.Handle;
        var ctx = Context("""{"sessionId":"ses_9","text":"hi"}""");
        await OpenCodeChat.ChatRoute(ctx, Config(sessions: true, chat: true), Source("opencode:ses_1"), default);
        Assert.Contains("\"error\":\"no-session\"", BodyOf(ctx));
        Assert.Empty(fake.Calls);
    }

    /// <summary>A listed id queues the prompt and answers ok:true; the prompt body carries the text.</summary>
    [Fact]
    public async Task Listed_id_answers_ok()
    {
        var fake = new FakeOpenCode();
        OpenCodeChat.TestSend = fake.Handle;
        var ctx = Context("""{"sessionId":"ses_1","text":"hi"}""");
        await OpenCodeChat.ChatRoute(ctx, Config(sessions: true, chat: true), Source("opencode:ses_1"), default);
        Assert.Contains("\"ok\":true", BodyOf(ctx));
        Assert.Single(fake.Calls); // only the prompt POST
        Assert.Contains("hi", fake.PromptBody ?? "");
    }

    /// <summary>A prompt the service does not know answers not-found.</summary>
    [Fact]
    public async Task Prompt_not_found()
    {
        var fake = new FakeOpenCode();
        OpenCodeChat.TestSend = fake.Handle;
        fake.Prompt = new HttpResponseMessage(HttpStatusCode.NotFound);
        var ctx = Context("""{"sessionId":"ses_1","text":"hi"}""");
        await OpenCodeChat.ChatRoute(ctx, Config(sessions: true, chat: true), Source("opencode:ses_1"), default);
        Assert.Contains("\"error\":\"not-found\"", BodyOf(ctx));
    }

    /// <summary>A send that fails answers send-fail, not a crash.</summary>
    [Fact]
    public async Task Send_failure_answers_send_fail()
    {
        var fake = new FakeOpenCode();
        OpenCodeChat.TestSend = fake.Handle;
        fake.Throw = new HttpRequestException("down");
        var ctx = Context("""{"sessionId":"ses_1","text":"hi"}""");
        await OpenCodeChat.ChatRoute(ctx, Config(sessions: true, chat: true), Source("opencode:ses_1"), default);
        Assert.Contains("\"error\":\"send-fail\"", BodyOf(ctx));
    }

    /// <summary>A listed session whose service is not on loopback is refused before any call: the Basic header never
    /// leaves the computer.</summary>
    [Fact]
    public async Task Non_loopback_service_is_refused()
    {
        var fake = new FakeOpenCode();
        OpenCodeChat.TestSend = fake.Handle;
        var svc = new OpenCodeApprovals.ServiceInfo("http://192.168.1.5:28894", "pw", "2.3.2");
        var ctx = Context("""{"sessionId":"ses_1","text":"hi"}""");
        await OpenCodeChat.ChatRoute(ctx, Config(sessions: true, chat: true), (_, _) => svc, default);
        Assert.Contains("\"error\":\"send-fail\"", BodyOf(ctx));
        Assert.Empty(fake.Calls);
    }
}
