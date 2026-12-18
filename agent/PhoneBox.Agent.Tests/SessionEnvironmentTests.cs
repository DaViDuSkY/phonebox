using PhoneBox.Agent;
using Xunit;

/// <summary>An agent started by the user manager before the desktop session takes the session's display variables.</summary>
public sealed class SessionEnvironmentTests
{
    // systemctl --user show-environment on Plasma 6.6 (Wayland), once the session imported its variables
    private const string Shown = """
        DBUS_SESSION_BUS_ADDRESS=unix:path=/run/user/1000/bus
        DISPLAY=:1
        HOME=/home/miki
        KDE_FULL_SESSION=true
        LANG=es_ES.UTF-8
        PATH=/usr/local/bin:/usr/bin
        WAYLAND_DISPLAY=wayland-0
        XAUTHORITY=/run/user/1000/xauth_pLSjFH
        XDG_CURRENT_DESKTOP=KDE
        XDG_SESSION_TYPE=wayland
        ODD=$'a\nb'
        """;

    [Fact]
    public void EveryMissingVariableIsTakenAndTheAgentsOwnAreKept()
    {
        var env = new Dictionary<string, string> { ["PATH"] = "/agent/path", ["LANG"] = "C", ["HOME"] = "/home/miki", ["DBUS_SESSION_BUS_ADDRESS"] = "unix:path=/run/user/1000/bus" };
        var taken = SessionEnvironment.Adopt(Shown, k => env.GetValueOrDefault(k), (k, v) => env[k] = v);
        Assert.Equal(["DISPLAY", "KDE_FULL_SESSION", "PATH", "WAYLAND_DISPLAY", "XAUTHORITY", "XDG_CURRENT_DESKTOP", "XDG_SESSION_TYPE"], taken);
        Assert.Equal("wayland-0", env["WAYLAND_DISPLAY"]);
        Assert.Equal("/agent/path:/usr/local/bin:/usr/bin", env["PATH"]); // the agent's folders first, the session's after
        Assert.Equal("C", env["LANG"]); // the agent has one: kept
        Assert.False(env.ContainsKey("ODD")); // escaped by systemd: left alone
        Assert.False(SessionEnvironment.NoDisplay(k => env.GetValueOrDefault(k)));
    }

    // Hyprland (Omarchy): the display first, the rest later from its start scripts (#1995)
    [Fact]
    public void VariablesASessionAddsLaterAreTakenOnTheNextLook()
    {
        var env = new Dictionary<string, string> { ["PATH"] = "/usr/local/bin:/usr/bin" };
        SessionEnvironment.Adopt("WAYLAND_DISPLAY=wayland-1\nDISPLAY=:0", k => env.GetValueOrDefault(k), (k, v) => env[k] = v);
        var later = SessionEnvironment.Adopt("""
            WAYLAND_DISPLAY=wayland-1
            DISPLAY=:0
            HYPRLAND_INSTANCE_SIGNATURE=abc_123
            QT_QPA_PLATFORMTHEME=qtengine
            OMARCHY_PATH=/usr/share/omarchy
            PATH=/home/u/.local/share/omarchy/bin:/usr/local/bin:/usr/bin
            """, k => env.GetValueOrDefault(k), (k, v) => env[k] = v);
        Assert.Equal(["HYPRLAND_INSTANCE_SIGNATURE", "QT_QPA_PLATFORMTHEME", "OMARCHY_PATH", "PATH"], later);
        Assert.Equal("/usr/share/omarchy", env["OMARCHY_PATH"]);
        Assert.Equal("/usr/local/bin:/usr/bin:/home/u/.local/share/omarchy/bin", env["PATH"]);
        // nothing new: nothing taken, PATH left as it is
        Assert.Empty(SessionEnvironment.Adopt("PATH=/usr/bin\nOMARCHY_PATH=/elsewhere", k => env.GetValueOrDefault(k), (k, v) => env[k] = v));
        Assert.Equal("/usr/share/omarchy", env["OMARCHY_PATH"]);
    }

    [Fact]
    public void AVariableTheAgentHasIsKept()
    {
        var env = new Dictionary<string, string> { ["DISPLAY"] = ":0" };
        SessionEnvironment.Adopt(Shown, k => env.GetValueOrDefault(k), (k, v) => env[k] = v);
        Assert.Equal(":0", env["DISPLAY"]);
    }

    [Theory]
    [InlineData("WAYLAND_DISPLAY=$'wayland\\x01'")] // systemd escaped it
    [InlineData("WAYLAND_DISPLAY=")]
    [InlineData("WAYLAND_DISPLAY")]
    [InlineData("")]
    public void AnOddOrEmptyValueIsLeftAlone(string shown)
    {
        var env = new Dictionary<string, string>();
        Assert.Empty(SessionEnvironment.Adopt(shown, k => env.GetValueOrDefault(k), (k, v) => env[k] = v));
        Assert.True(SessionEnvironment.NoDisplay(k => env.GetValueOrDefault(k)));
    }

    [Theory]
    [InlineData("/usr/bin::/opt/bin", "/usr/bin:/session/bin", "/usr/bin::/opt/bin:/session/bin")] // its own PATH kept as it is
    [InlineData(null, "/usr/bin:/session/bin", "/usr/bin:/session/bin")] // none: no current-folder entry added
    [InlineData("/usr/bin", "/usr/bin", null)] // nothing new
    public void PathGainsOnlyTheSessionsNewFolders(string? own, string session, string? merged) =>
        Assert.Equal(merged, SessionEnvironment.MergePath(own, session));
}
