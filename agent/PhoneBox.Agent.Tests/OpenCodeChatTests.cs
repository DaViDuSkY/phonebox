using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// OpenCode chat routes: every switch gates a call to OpenCode (an off answer names the switch, nothing is asked),
/// the id and the prompt length are refused before any call, and a listed id streams the reply through a fake
/// service. The routes are driven directly (OpenCodeChat's route methods) with a fake transport handler.
/// </summary>
public sealed class OpenCodeChatTests : IDisposable
{
    /// <summary>The fake OpenCode service: its session list, its message reads and its prompt answer.</summary>
    private sealed class FakeOpenCode
    {
        public readonly List<string> Calls = [];
        public string SessionsJson = """{"data":[{"id":"ses_1","title":"Chat","time":{"updated":1000}}]}""";
        /// <summary>What /message answers, built per request (null → an empty list).</summary>
        public Func<string>? Messages;
        public HttpResponseMessage Prompt = new(HttpStatusCode.OK);

        public Task<HttpResponseMessage> Handle(HttpRequestMessage req, CancellationToken ct)
        {
            var url = req.RequestUri!.AbsoluteUri;
            lock (Calls) Calls.Add(req.Method.Method + " " + url);
            if (req.Method == HttpMethod.Post) return Task.FromResult(Prompt);
            var data = url.Contains("/message") ? (Messages?.Invoke() ?? """{"data":[]}""") : SessionsJson;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(data, Encoding.UTF8, "application/json") });
        }
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("pb-opencode-chat-").FullName;
    private readonly string? _oldXdg = Environment.GetEnvironmentVariable("XDG_STATE_HOME");

    public OpenCodeChatTests()
    {
        // the service.json is looked up under XDG_STATE_HOME first: point it at a fake one for the tests
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", _dir);
        Directory.CreateDirectory(Path.Combine(_dir, "opencode"));
        File.WriteAllText(Path.Combine(_dir, "opencode", "service.json"),
            """{"url":"http://127.0.0.1:28894","password":"pw","version":"2.3.2"}""");
    }

    public void Dispose()
    {
        OpenCodeChat.TestSend = null;
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", _oldXdg);
        Directory.Delete(_dir, recursive: true);
    }

    private ConfigStore Config(bool sessions = false, bool titles = false, bool conversation = false, bool chat = false)
    {
        var path = Path.Combine(_dir, "cfg-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            opencode = new { sessions, shareSessionTitles = titles, shareConversation = conversation, chat },
        }));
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

    /// <summary>With the Chat switch off the route answers chat-off and asks OpenCode nothing.</summary>
    [Fact]
    public async Task Chat_off_names_the_switch_and_asks_nothing()
    {
        var fake = new FakeOpenCode();
        OpenCodeChat.TestSend = fake.Handle;
        var ctx = Context("""{"sessionId":"ses_1","text":"hi"}""");
        await OpenCodeChat.ChatRoute(ctx, Config(chat: false), default);
        Assert.Contains("\"code\":\"chat-off\"", BodyOf(ctx));
        Assert.Empty(fake.Calls);
    }

    /// <summary>With OpenCode.Sessions off the list answers off and asks OpenCode nothing.</summary>
    [Fact]
    public async Task Sessions_off_names_the_switch_and_asks_nothing()
    {
        var fake = new FakeOpenCode();
        OpenCodeChat.TestSend = fake.Handle;
        var ctx = Context();
        await OpenCodeChat.SessionsRoute(ctx, Config(sessions: false), default);
        var body = BodyOf(ctx);
        Assert.Contains("\"off\":true", body);
        Assert.Contains("\"sessions\":[]", body);
        Assert.Empty(fake.Calls);
    }

    /// <summary>With ShareConversation off the history answers off and asks OpenCode nothing.</summary>
    [Fact]
    public async Task Messages_off_names_the_switch_and_asks_nothing()
    {
        var fake = new FakeOpenCode();
        OpenCodeChat.TestSend = fake.Handle;
        var ctx = Context();
        await OpenCodeChat.MessagesRoute(ctx, "ses_1", Config(conversation: false), default);
        var body = BodyOf(ctx);
        Assert.Contains("\"off\":true", body);
        Assert.Contains("\"messages\":[]", body);
        Assert.Empty(fake.Calls);
    }

    /// <summary>Titles blank out unless ShareSessionTitles is on; the list is still read when Sessions is on.</summary>
    [Fact]
    public async Task Titles_need_their_own_switch()
    {
        var fake = new FakeOpenCode();
        OpenCodeChat.TestSend = fake.Handle;
        var ctx = Context();
        await OpenCodeChat.SessionsRoute(ctx, Config(sessions: true, titles: false), default);
        Assert.Contains("\"title\":\"\"", BodyOf(ctx));
        Assert.Single(fake.Calls);

        ctx = Context();
        await OpenCodeChat.SessionsRoute(ctx, Config(sessions: true, titles: true), default);
        Assert.Contains("\"title\":\"Chat\"", BodyOf(ctx));
    }

    /// <summary>A malformed id is refused before any call to OpenCode.</summary>
    [Fact]
    public async Task Bad_id_is_refused()
    {
        var fake = new FakeOpenCode();
        OpenCodeChat.TestSend = fake.Handle;
        var ctx = Context("""{"sessionId":"not-an-id","text":"hi"}""");
        await OpenCodeChat.ChatRoute(ctx, Config(chat: true), default);
        Assert.Contains("\"code\":\"bad-id\"", BodyOf(ctx));
        Assert.Empty(fake.Calls);
    }

    /// <summary>An over-long prompt is refused before any call to OpenCode.</summary>
    [Fact]
    public async Task Too_long_is_refused()
    {
        var fake = new FakeOpenCode();
        OpenCodeChat.TestSend = fake.Handle;
        var ctx = Context(JsonSerializer.Serialize(new { sessionId = "ses_1", text = new string('x', OpenCodeChat.MaxPromptChars + 1) }));
        await OpenCodeChat.ChatRoute(ctx, Config(chat: true), default);
        Assert.Contains("\"code\":\"too-long\"", BodyOf(ctx));
        Assert.Empty(fake.Calls);
    }

    /// <summary>An id the agent does not list is refused (the list is read, nothing else is asked).</summary>
    [Fact]
    public async Task Unlisted_id_is_refused()
    {
        var fake = new FakeOpenCode();
        OpenCodeChat.TestSend = fake.Handle;
        var ctx = Context("""{"sessionId":"ses_9","text":"hi"}""");
        await OpenCodeChat.ChatRoute(ctx, Config(chat: true), default);
        Assert.Contains("\"code\":\"no-session\"", BodyOf(ctx));
        Assert.Single(fake.Calls); // the session list, and nothing else
    }

    /// <summary>A listed id streams the reply: the prompt is queued and the assistant's text arrives as delta, done.</summary>
    [Fact]
    public async Task Listed_id_streams_the_reply()
    {
        var fake = new FakeOpenCode();
        OpenCodeChat.TestSend = fake.Handle;
        fake.Messages = () => JsonSerializer.Serialize(new
        {
            data = new[]
            {
                new
                {
                    id = "msg_1", type = "assistant", finish = "stop",
                    time = new { created = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 5000 },
                    content = new[] { new { type = "text", text = "Hello!" } },
                },
            },
        });
        var ctx = Context("""{"sessionId":"ses_1","text":"hi"}""");
        await OpenCodeChat.ChatRoute(ctx, Config(chat: true), default);
        var body = BodyOf(ctx);
        Assert.Contains("\"type\":\"delta\"", body);
        Assert.Contains("Hello!", body);
        Assert.Contains("\"type\":\"done\"", body);
        Assert.Equal(3, fake.Calls.Count); // the session list, the prompt POST and the message read
    }
}
