using System.Diagnostics;
using System.Text;

namespace IndexNode.Claude;

/// <summary>Finding the Claude CLI and starting it: UTF-8 pipes, the token only through the child's environment, a whole-tree kill.</summary>
public static class ClaudeCli
{
    /// <summary>--claude, else env INDEXNODE_CLAUDE_EXE, else claude(.exe/.cmd) on PATH, else ~/.local/bin; null when none is found.</summary>
    public static string? Find(string? flag, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        foreach (var c in new[] { flag, env("INDEXNODE_CLAUDE_EXE") })
            if (!string.IsNullOrWhiteSpace(c)) return File.Exists(c.Trim()) ? Path.GetFullPath(c.Trim()) : null;
        var names = OperatingSystem.IsWindows() ? new[] { "claude.exe", "claude.cmd" } : new[] { "claude" };
        var dirs = (env("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).ToList();
        dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"));
        foreach (var dir in dirs)
            foreach (var n in names) { try { var p = Path.Combine(dir.Trim('"'), n); if (File.Exists(p)) return p; } catch (ArgumentException) { } }
        return null;
    }

    /// <summary>A start info for the CLI (a .cmd goes through cmd.exe, a .dll through dotnet: the tests' fake), UTF-8 on all three pipes.
    /// Inherited CLAUDE* variables are dropped (a nested Claude Code session marks itself with them) except the sign-in token and the config dir; so are the ANTHROPIC_* key, token and base URL.</summary>
    public static ProcessStartInfo StartInfo(string exe, IEnumerable<string> args, string cwd)
    {
        var ext = Path.GetExtension(exe).ToLowerInvariant();
        var psi = ext switch
        {
            ".cmd" or ".bat" => new ProcessStartInfo("cmd.exe") { ArgumentList = { "/d", "/s", "/c", exe } },
            ".dll" => new ProcessStartInfo("dotnet") { ArgumentList = { exe } },
            _ => new ProcessStartInfo(exe),
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.WorkingDirectory = cwd; psi.UseShellExecute = false; psi.CreateNoWindow = true;
        psi.RedirectStandardInput = psi.RedirectStandardOutput = psi.RedirectStandardError = true;
        psi.StandardOutputEncoding = psi.StandardErrorEncoding = psi.StandardInputEncoding = new UTF8Encoding(false);
        foreach (var k in psi.Environment.Keys.ToList())
            if (Dropped(k)) psi.Environment.Remove(k);
        return psi;
    }

    /// <summary>A variable the CLI must not inherit: the CLAUDE* marks of a nested session, and ANTHROPIC_API_KEY / ANTHROPIC_AUTH_TOKEN / ANTHROPIC_BASE_URL,
    /// which would send the call to the paid API or another gateway in place of the CLI's own sign-in (the reason this endpoint exists).</summary>
    public static bool Dropped(string k) =>
        (k.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase) && !k.Equals("CLAUDE_CODE_OAUTH_TOKEN", StringComparison.OrdinalIgnoreCase) && !k.Equals("CLAUDE_CONFIG_DIR", StringComparison.OrdinalIgnoreCase))
        || k.Equals("ANTHROPIC_API_KEY", StringComparison.OrdinalIgnoreCase) || k.Equals("ANTHROPIC_AUTH_TOKEN", StringComparison.OrdinalIgnoreCase) || k.Equals("ANTHROPIC_BASE_URL", StringComparison.OrdinalIgnoreCase);

    /// <summary>The CLI's version line ("2.1.296 (Claude Code)"), or null when it does not answer.</summary>
    public static async Task<string?> VersionAsync(string exe)
    {
        try
        {
            using var p = Process.Start(StartInfo(exe, ["--version"], Environment.CurrentDirectory))!;
            p.StandardInput.Close();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var o = await p.StandardOutput.ReadToEndAsync(cts.Token);
            await p.WaitForExitAsync(cts.Token);
            return p.ExitCode == 0 ? o.Trim().Split('\n')[0].Trim() : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>Kills the process and every child (Windows and Linux); never throws.</summary>
    public static void KillTree(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (Exception) { }
    }
}
