using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PhoneBox.Agent;

/// <summary>
/// Linux: the desktop session's variables for an agent started before the session was up. The systemd user service is
/// wanted by default.target, which is reached before KDE Plasma or GNOME start their compositor and import
/// WAYLAND_DISPLAY, DISPLAY and the rest into the user manager (Plasma 6: about half a second later). Started that early,
/// the agent saw neither display: Wayland was taken for X11 (keys through xdotool, the screen off through xset, no
/// "app in front" from KWin) until it was restarted. This looks at the user manager's environment for the first minutes
/// and takes every variable the agent's own environment lacks, so its checks and the programs it starts (shortcuts)
/// see the session as a terminal does. A session can import its variables in steps (Hyprland first the display, then
/// HYPRLAND_INSTANCE_SIGNATURE, QT_QPA_*, its own paths and a longer PATH from its start scripts, #1995), so it keeps
/// looking for a minute after a display appears. Nothing the agent has is replaced; PATH only gains the session's
/// folders it lacks, after its own.
/// </summary>
internal sealed class SessionEnvironment(ILogger<SessionEnvironment> log) : BackgroundService
{
    /// <summary>How long the agent waits for a session to appear (a login that is slow, or none at all).</summary>
    internal static readonly TimeSpan WaitFor = TimeSpan.FromMinutes(3);
    /// <summary>How long it keeps taking variables after a display appeared: the session's start scripts run on.</summary>
    internal static readonly TimeSpan Settle = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan Every = TimeSpan.FromSeconds(2);

    /// <summary>Whether no display is known yet.</summary>
    internal static bool NoDisplay(Func<string, string?> env) =>
        env("WAYLAND_DISPLAY") is not { Length: > 0 } && env("DISPLAY") is not { Length: > 0 };

    /// <summary>
    /// Takes from <paramref name="shown"/> (<c>systemctl --user show-environment</c>: KEY=VALUE lines) every variable
    /// the agent lacks, and the PATH folders it lacks (added after its own). A value systemd had to escape
    /// (<c>$'…'</c>) or with a control character is left alone. Returns the names taken or changed.
    /// </summary>
    internal static List<string> Adopt(string? shown, Func<string, string?> get, Action<string, string> set)
    {
        var taken = new List<string>();
        foreach (var raw in (shown ?? "").Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq];
            var value = line[(eq + 1)..];
            if (value.Length == 0 || value.StartsWith("$'", StringComparison.Ordinal) || value.Any(char.IsControl)) continue;
            if (key == "PATH")
            {
                if (MergePath(get(key), value) is { } path) { set(key, path); taken.Add(key); }
                continue;
            }
            if (get(key) is { Length: > 0 }) continue;
            set(key, value);
            taken.Add(key);
        }
        return taken;
    }

    /// <summary>The agent's PATH followed by the session's folders it lacks; null when it lacks none.</summary>
    internal static string? MergePath(string? own, string session)
    {
        var mine = (own ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries);
        var extra = session.Split(':', StringSplitOptions.RemoveEmptyEntries).Where(d => !mine.Contains(d)).Distinct().ToList();
        if (extra.Count == 0) return null;
        // the agent's own PATH is kept exactly as it is (an empty entry, the current folder, included)
        return string.IsNullOrEmpty(own) ? string.Join(':', extra) : own + ":" + string.Join(':', extra);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux() || !NoDisplay(Environment.GetEnvironmentVariable)) return;
        var until = DateTime.UtcNow + WaitFor;
        DateTime? settleUntil = null;
        var taken = new List<string>();
        while (!ct.IsCancellationRequested && DateTime.UtcNow < (settleUntil ?? until))
        {
            foreach (var name in Adopt(Sh.Run("systemctl", "--user", "show-environment"), Environment.GetEnvironmentVariable,
                (k, v) => Environment.SetEnvironmentVariable(k, v)))
                if (!taken.Contains(name)) taken.Add(name);
            if (settleUntil is null && !NoDisplay(Environment.GetEnvironmentVariable))
            {
                log.LogInformation("desktop session found after the agent started: took {Vars} from the user manager", string.Join(", ", taken));
                settleUntil = DateTime.UtcNow + Settle;
                taken.Clear();
            }
            try { await Task.Delay(Every, ct); } catch (OperationCanceledException) { return; }
        }
        if (ct.IsCancellationRequested) return;
        if (settleUntil is null) log.LogInformation("no desktop session (no Wayland or X11 display) in the user manager");
        else if (taken.Count > 0) log.LogInformation("the desktop session added {Vars} afterwards: taken too", string.Join(", ", taken));
    }
}
