using PhoneBox.Agent;
using Xunit;

// #994: two Keychain items can share the "Claude Code-credentials" service, the user's own sign-in and a stale one saved
// under the account "unknown"; `security` without `-a` returns whichever it finds first.
public class ClaudeKeychainAccountTests
{
    private const string Service = "Claude Code-credentials";
    private const string SignIn = "{\"claudeAiOauth\":{\"accessToken\":\"t\"}}";
    private const string McpOnly = "{\"mcpOAuth\":{}}";

    [Fact]
    public void Reads_the_users_own_item_first()
    {
        var calls = new List<string[]>();
        var read = QuotaMonitor.ReadKeychainItem(Service, "alice", args =>
        {
            calls.Add(args);
            return args.Contains("-a") ? SignIn + "\n" : McpOnly;
        });

        Assert.Equal(SignIn, read);
        var call = Assert.Single(calls);
        Assert.Equal(["find-generic-password", "-s", Service, "-a", "alice", "-w"], call);
    }

    [Fact]
    public void Without_the_users_own_item_it_reads_as_before()
    {
        var calls = new List<string[]>();
        var read = QuotaMonitor.ReadKeychainItem(Service, "alice", args =>
        {
            calls.Add(args);
            return args.Contains("-a") ? null : SignIn;
        });

        Assert.Equal(SignIn, read);
        Assert.Equal(2, calls.Count);
        Assert.Equal(["find-generic-password", "-s", Service, "-w"], calls[1]);
    }

    [Fact]
    public void A_blank_own_item_falls_back_to_the_old_read()
    {
        var calls = new List<string[]>();
        var read = QuotaMonitor.ReadKeychainItem(Service, "alice", args =>
        {
            calls.Add(args);
            return args.Contains("-a") ? "\n" : SignIn;
        });

        Assert.Equal(SignIn, read);
        Assert.Equal(2, calls.Count);
        Assert.DoesNotContain("-a", calls[1]);
    }

    [Fact]
    public void Nothing_found_is_null()
    {
        Assert.Null(QuotaMonitor.ReadKeychainItem(Service, "alice", _ => null));
    }

    [Fact]
    public void An_unknown_user_name_skips_the_account_read()
    {
        var calls = new List<string[]>();
        var read = QuotaMonitor.ReadKeychainItem(Service, "", args => { calls.Add(args); return McpOnly; });

        Assert.Equal(McpOnly, read);
        Assert.DoesNotContain("-a", Assert.Single(calls));
    }

    [Fact]
    public void The_suffixed_item_of_another_folder_is_read_the_same_way()
    {
        var service = QuotaMonitor.KeychainServiceFor("/Users/alice/.claude-work");
        string[]? first = null;
        QuotaMonitor.ReadKeychainItem(service, "alice", args => { first ??= args; return SignIn; });

        Assert.NotNull(first);
        Assert.Equal(["find-generic-password", "-s", service, "-a", "alice", "-w"], first);
    }
}
