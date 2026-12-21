using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace IndexNode;

/// <summary>Finds yt-dlp, ffmpeg and ffprobe on PATH, or downloads pinned releases into the tools folder beside the config.</summary>
public sealed class Tools(HttpClient http, NodeConfig? config = null) : ITools
{
    public const string YtDlpVersion = "2026.10.26";

    /// <summary>sha256 of the yt-dlp release assets of <see cref="YtDlpVersion"/> (from its SHA2-256SUMS).</summary>
    public static readonly Dictionary<string, string> YtDlpSha256 = new()
    {
        ["yt-dlp"] = "e51e69e89489f199530f13d32a4342da3ddb2cf34842f364603a066db05afbf3",
        ["yt-dlp.exe"] = "f5389d3698ecde4ef06f4e6b1ce0294fe9ac1396228c8990b8d3416d6d177a7d",
        ["yt-dlp_linux"] = "767ba9dce7052aa196f8b12652f433d76de128ba168966fa84b6394d5e6c6795",
        ["yt-dlp_linux_aarch64"] = "e87e9533e89fe5889abaa21f5114dfe7756d6aa6219b83551add04d48b18e483",
        ["yt-dlp_macos"] = "0f922c15ccc0b83eefa1c8bc9104e434318c4bf16e408e1ee93b7745a6efe0aa",
    };

    /// <summary>The pinned ffmpeg build (BtbN autobuild of the n9.0 branch, GPL, with libsvtav1): one asset per platform, with its sha256.
    /// 0.13.78: served from our own mirror release (unchanged copies of BtbN autobuild-2026-11-27-12-42), because BtbN deletes autobuilds
    /// after about two weeks: the earlier pin (autobuild-2026-11-13-12-43) answered 404 on 2026-11-27 and new nodes could not sample.</summary>
    public const string FfmpegVersion = "n9.0.2-982-g836df4e858";
    public sealed record FfmpegAsset(string Url, string Sha256, bool Zip);
    public const string FfmpegMirrorTag = "tools-ffmpeg-" + FfmpegVersion;
    private const string FfmpegBase = "https://github.com/" + EnsureCommand.Repo + "/releases/download/" + FfmpegMirrorTag + "/ffmpeg-" + FfmpegVersion + "-";

    public static FfmpegAsset FfmpegFor(bool windows, bool arm) => windows
        ? new(FfmpegBase + "win64-gpl-9.0.zip", "a9c7e217d2fdbac732c90aa080bda550a75240f2c290ecb7d09cc78a5ef17679", true)
        : arm ? new(FfmpegBase + "linuxarm64-gpl-9.0.tar.xz", "c384a7a2bc6268a51b0a4d2d79ac647cd5e0360379f13db563646262dd3525da", false)
              : new(FfmpegBase + "linux64-gpl-9.0.tar.xz", "a236601b679237dece06c8dbf1662cdb138f197c8109c9fa4ae5f0e884d61ffb", false);

    /// <summary>Set by tests: replaces the yt-dlp process (same arguments as the real run, after the JS-runtime flags).</summary>
    public Func<IReadOnlyList<string>, CancellationToken, Action<string>?, Task<ProcResult>>? YtDlpOverride { get; set; }

    /// <summary>
    /// yt-dlp needs a JavaScript runtime for YouTube. The config's ytdlp.jsRuntime wins ("node", "deno:/path/to/deno", ...);
    /// otherwise node on PATH, else deno. Null when none is available.
    /// </summary>
    public static string? ChooseJsRuntime(string? configured, Func<string, string?> onPath)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim().Equals("none", StringComparison.OrdinalIgnoreCase) ? null : configured.Trim();
        if (onPath("node") is { } n) return "node:" + n;
        if (onPath("deno") is { } d) return "deno:" + d;
        return null;
    }

    public string? JsRuntime => ChooseJsRuntime(config?.Ytdlp?.JsRuntime, OnPath);

    /// <summary>One line per tool for `indexnode tools status`.</summary>
    public IReadOnlyList<string> Status()
    {
        var lines = new List<string>();
        var cmd = config?.Ytdlp?.Command;
        lines.Add("yt-dlp:     " + (cmd is { Length: > 0 } ? string.Join(' ', cmd) + " (configured)" : OnPath("yt-dlp") ?? InTools("yt-dlp") ?? "not installed (downloaded on first use)") + $"  [pinned {YtDlpVersion}]");
        lines.Add("js runtime: " + (JsRuntime is { } js ? js + (string.IsNullOrWhiteSpace(config?.Ytdlp?.JsRuntime) ? " (found on PATH)" : " (configured)") : "NONE: YouTube downloads need node or deno on PATH, or: indexnode config set ytdlp.js-runtime node:/path/to/node"));
        lines.Add("ffmpeg:      " + (InTools("ffmpeg") ?? OnPath("ffmpeg") ?? $"not installed (indexnode tools install --ffmpeg fetches the pinned build {FfmpegVersion})"));
        lines.Add("ffprobe:     " + (InTools("ffprobe") ?? OnPath("ffprobe") ?? "not installed"));
        return lines;
    }
    private string? ytdlp, ffmpeg, ffprobe;
    /// <summary>Wall-clock limit and no-output limit of every yt-dlp / ffmpeg / ffprobe child run through Tools (config ytdlp.timeoutMinutes / idleMinutes, flags --child-timeout-minutes / --child-idle-minutes; 0 turns one off). A full video download at 480p must fit in the wall-clock limit.</summary>
    public ChildLimits Limits { get; set; } = new(config?.Ytdlp?.TimeoutMinutes is { } tm ? TimeSpan.FromMinutes(tm) : YtDlpConfig.DefaultTimeout, config?.Ytdlp?.IdleMinutes is { } im ? TimeSpan.FromMinutes(im) : YtDlpConfig.DefaultIdle);
    /// <summary>Tests: use these ffmpeg/ffprobe instead of looking them up (other tests change PATH).</summary>
    public void UseFfmpeg(string ffmpegPath, string ffprobePath) { ffmpeg = ffmpegPath; ffprobe = ffprobePath; }
    private readonly SemaphoreSlim gate = new(1, 1);

    private static string Exe(string n) => OperatingSystem.IsWindows() ? n + ".exe" : n;

    public static string? OnPath(string name)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try { var f = Path.Combine(dir, Exe(name)); if (File.Exists(f)) return f; } catch { }
        }
        return null;
    }

    private static string? InTools(string name) { var f = Path.Combine(NodeConfig.ToolsDir(), Exe(name)); return File.Exists(f) ? f : null; }

    public const string BlockedHint = "yt-dlp could not start (blocked by Windows App Control / policy?). Run: indexnode tools install --ytdlp-zipapp  (uses the yt-dlp zipapp through your Python)";

    /// <summary>The configured command prefix (ytdlp.command), or the yt-dlp executable.</summary>
    public async Task<string[]> YtDlpCommandAsync(CancellationToken ct) =>
        config?.Ytdlp?.Command is { Length: > 0 } c ? c : [await YtDlpAsync(ct)];

    public const string ExtraArgsEnv = "INDEXNODE_YTDLP_EXTRA_ARGS";

    /// <summary>The argument list of one yt-dlp call: the JS runtime, then INDEXNODE_YTDLP_EXTRA_ARGS (e.g. the PO token provider: --extractor-args "youtubepot-bgutilhttp:base_url=http://127.0.0.1:4416"), then the call's own. They go in front so the call's last argument stays the URL.</summary>
    public static string[] ExtraArgs(string? env, string? jsRuntime, IEnumerable<string> args)
        => [.. jsRuntime is { } js ? new[] { "--js-runtimes", js } : [], .. SplitArgs(env), .. args];

    /// <summary>Splits an argument string on spaces; "double" or 'single' quotes keep spaces in one argument (no escapes).</summary>
    public static List<string> SplitArgs(string? s)
    {
        var r = new List<string>(); if (string.IsNullOrWhiteSpace(s)) return r;
        var cur = new System.Text.StringBuilder(); char q = '\0'; bool has = false;
        foreach (var c in s)
        {
            if (q != '\0') { if (c == q) q = '\0'; else cur.Append(c); }
            else if (c is '"' or '\'') { q = c; has = true; }
            else if (char.IsWhiteSpace(c)) { if (has || cur.Length > 0) { r.Add(cur.ToString()); cur.Clear(); has = false; } }
            else cur.Append(c);
        }
        if (has || cur.Length > 0) r.Add(cur.ToString());
        return r;
    }

    /// <summary>Runs yt-dlp through the launcher; a start failure that looks like a policy block says so and names the fix.</summary>
    public Task<ProcResult> RunYtDlpAsync(IEnumerable<string> args, CancellationToken ct, Action<string>? onStdout = null) => RunYtDlpAsync(args, ct, onStdout, null);

    private async Task<ProcResult> RunYtDlpAsync(IEnumerable<string> args, CancellationToken ct, Action<string>? onStdout, string? workDir)
    {
        var withJs = ExtraArgs(Environment.GetEnvironmentVariable(ExtraArgsEnv), JsRuntime, args);
        if (YtDlpOverride != null) return await YtDlpOverride(withJs, ct, onStdout);
        var (file, full) = YtDlpLauncher.Compose(await YtDlpCommandAsync(ct), withJs);
        ProcResult r;
        try { r = await Proc.RunAsync(file, full, ct, onStdout, null, workDir, Limits); }
        catch (System.ComponentModel.Win32Exception e) when (YtDlpLauncher.LooksBlocked(e.Message, e.NativeErrorCode)) { throw new InvalidOperationException(BlockedHint + " [" + e.Message + "]"); }
        catch (System.ComponentModel.Win32Exception e) when (config?.Ytdlp?.Command is null) { throw new InvalidOperationException($"yt-dlp could not start ({e.Message}). If App Control blocks it, run: indexnode tools install --ytdlp-zipapp"); }
        catch (System.ComponentModel.Win32Exception e) { throw new InvalidOperationException($"the configured ytdlp.command could not start ({e.Message}); check it, or run: indexnode tools install --ytdlp-zipapp"); }
        if (r.ExitCode != 0 && YtDlpLauncher.LooksBlocked(r.Stderr, r.ExitCode)) throw new InvalidOperationException(BlockedHint);
        return r;
    }

    // ---- ITools: local processes, workspaces are folders under the temp directory ----

    public Task<IToolWorkspace> CreateWorkspaceAsync(string name, CancellationToken ct) => Task.FromResult<IToolWorkspace>(new LocalWorkspace(name));

    public async Task<ProcResult> RunAsync(IToolWorkspace ws, string tool, IReadOnlyList<string> args, CancellationToken ct, Action<string>? onStdout = null)
    {
        var dir = ((LocalWorkspace)ws).Dir;
        switch (tool)
        {
            case "yt-dlp":
                var full = new List<string>();
                // yt-dlp makes the folder of its -o template itself; a stand-in launcher may not
                var oi = args.ToList().IndexOf("-o");
                if (oi >= 0 && oi + 1 < args.Count && Path.GetDirectoryName(Path.Combine(dir, args[oi + 1])) is { Length: > 0 } od) Directory.CreateDirectory(od);
                // the comments snapshot runs without cookies and without ffmpeg; every other run gets both
                if (!args.Contains("--write-comments"))
                {
                    full.Add("--ffmpeg-location"); full.Add(Path.GetDirectoryName(await FfmpegAsync(ct))!);
                    var cookies = Environment.GetEnvironmentVariable("INDEXNODE_COOKIES");
                    if (!string.IsNullOrEmpty(cookies)) { full.Add("--cookies"); full.Add(cookies); }
                }
                full.AddRange(args);
                return await RunYtDlpAsync(full, ct, onStdout, dir);
            case "ffmpeg": return await Proc.RunAsync(await FfmpegAsync(ct), args, ct, onStdout, null, dir, Limits);
            case "ffprobe": return await Proc.RunAsync(await FfprobeAsync(ct), args, ct, onStdout, null, dir, Limits);
            default: throw new ArgumentException("unknown tool " + tool);
        }
    }

    /// <summary>Downloads the official yt-dlp zipapp (release asset "yt-dlp", no extension) and returns the command to store.</summary>
    public async Task<string[]> InstallYtDlpZipappAsync(CancellationToken ct)
    {
        var dest = Path.Combine(NodeConfig.ToolsDir(), "yt-dlp.pyz");
        await Download($"https://github.com/yt-dlp/yt-dlp/releases/download/{YtDlpVersion}/yt-dlp", dest, ct);
        return [OnPath("python") ?? OnPath("python3") ?? (OperatingSystem.IsWindows() ? "python" : "python3"), dest];
    }

    public async Task<string> YtDlpAsync(CancellationToken ct)
    {
        if (ytdlp != null) return ytdlp;
        await gate.WaitAsync(ct);
        try
        {
            ytdlp ??= OnPath("yt-dlp") ?? InTools("yt-dlp") ?? await InstallYtDlpAsync(ct);
            return ytdlp;
        }
        finally { gate.Release(); }
    }

    /// <summary>What the selected stages need from ffmpeg: the libsvtav1 encoder (frames, keyframes, compress) and an AV1 decoder (stages that read those chunks).</summary>
    public static IReadOnlyList<string> MissingFfmpegCapabilities(IEnumerable<string> stages, string encoders, string decoders)
    {
        var st = stages.ToHashSet(); var missing = new List<string>();
        bool Has(string text, string name) => text.Split('\n').Any(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: > 1 } p && p[1] == name);
        if ((st.Contains("frames") || st.Contains("process")) && !Has(encoders, "libsvtav1")) missing.Add("encoder libsvtav1");
        if (st.Any(x => x is "process" or "frames" or "sscd" or "clip" or "cast" or "ocrsubs") && !(Has(decoders, "libdav1d") || Has(decoders, "libaom-av1") || Has(decoders, "av1"))) missing.Add("an AV1 decoder (libdav1d)");
        return missing;
    }

    /// <summary>Startup check: the resolved ffmpeg must have what the selected stages need; otherwise fail now, naming the path, instead of failing jobs and burning retries.</summary>
    public async Task CheckFfmpegAsync(IEnumerable<string> stages, CancellationToken ct)
    {
        var st = stages.ToList();
        if (!st.Any(x => x is "process" or "frames" or "sscd" or "clip" or "cast" or "ocrsubs")) return;
        var ff = await FfmpegAsync(ct);
        var enc = await Proc.RunAsync(ff, ["-hide_banner", "-encoders"], ct);
        var dec = await Proc.RunAsync(ff, ["-hide_banner", "-decoders"], ct);
        var missing = MissingFfmpegCapabilities(st, enc.Stdout, dec.Stdout);
        if (missing.Count > 0)
            throw new InvalidOperationException($"ffmpeg at {ff} lacks {string.Join(" and ", missing)}, which the selected stages ({string.Join(',', st)}) need. Run: indexnode tools install --ffmpeg (IndexNode's own build in {NodeConfig.ToolsDir()} is preferred over PATH), or remove the stages that need it.");
    }

    public async Task<string> FfmpegAsync(CancellationToken ct) { await EnsureFfAsync(ct); return ffmpeg!; }
    public async Task<string> FfprobeAsync(CancellationToken ct) { await EnsureFfAsync(ct); return ffprobe!; }

    private async Task EnsureFfAsync(CancellationToken ct)
    {
        if (ffmpeg != null && ffprobe != null) return;
        await gate.WaitAsync(ct);
        try
        {
            // IndexNode's own installed tools (indexnode tools install) win over whatever ffmpeg happens to be on PATH (e.g. a chocolatey essentials build without libsvtav1)
            ffmpeg = InTools("ffmpeg") ?? OnPath("ffmpeg");
            ffprobe = InTools("ffprobe") ?? OnPath("ffprobe");
            if (ffmpeg == null || ffprobe == null) { await InstallFfmpegAsync(ct); ffmpeg = InTools("ffmpeg"); ffprobe = InTools("ffprobe"); }
            if (ffmpeg == null || ffprobe == null) throw new InvalidOperationException("ffmpeg/ffprobe not found and could not be installed");
        }
        finally { gate.Release(); }
    }

    private async Task Download(string url, string dest, CancellationToken ct, string? sha256 = null)
    {
        Log.Info($"tools: downloading {url}");
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        if (sha256 != null) { await Fetch.VerifiedAsync(http, url, dest, sha256, ct); return; }
        using var r = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        r.EnsureSuccessStatusCode();
        await using var fs = File.Create(dest);
        await r.Content.CopyToAsync(fs, ct);
        Traffic.Current.Add(Traffic.OtherIn, fs.Length);
    }

    /// <summary>Downloads the pinned yt-dlp (sha256-checked) into the tools folder, unless it is already there.</summary>
    public async Task<string> InstallYtDlpPinnedAsync(CancellationToken ct) => InTools("yt-dlp") ?? await InstallYtDlpAsync(ct);

    private async Task<string> InstallYtDlpAsync(CancellationToken ct)
    {
        var arm = RuntimeInformation.OSArchitecture == Architecture.Arm64;
        var asset = OperatingSystem.IsWindows() ? "yt-dlp.exe" : OperatingSystem.IsMacOS() ? "yt-dlp_macos" : arm ? "yt-dlp_linux_aarch64" : "yt-dlp_linux";
        var dest = Path.Combine(NodeConfig.ToolsDir(), Exe("yt-dlp"));
        await Download($"https://github.com/yt-dlp/yt-dlp/releases/download/{YtDlpVersion}/{asset}", dest, ct, YtDlpSha256.GetValueOrDefault(asset));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(dest, (UnixFileMode)0b111_101_101);
        return dest;
    }

    public Task InstallFfmpegPinnedAsync(CancellationToken ct) => InstallFfmpegAsync(ct);

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> VersionLines = new(StringComparer.Ordinal);
    /// <summary>2026-12-13: the first line of `ffmpeg -version` up to the copyright (e.g. "ffmpeg version n9.0.2-982-g836df4e858") of the ffmpeg this instance resolves; recorded in vectors.json and compared by the check server.</summary>
    public async Task<string> FfmpegVersionAsync(CancellationToken ct)
    {
        var ff = await FfmpegAsync(ct);
        if (VersionLines.TryGetValue(ff, out var v)) return v;
        var r = await Proc.RunAsync(ff, ["-version"], ct);
        var line = (r.Stdout.Split('\n').FirstOrDefault() ?? "").Trim(); var c = line.IndexOf(" Copyright", StringComparison.Ordinal); if (c > 0) line = line[..c];
        return VersionLines[ff] = line.Length > 0 ? line : "unknown";
    }

    /// <summary>2026-12-13: this instance's ffmpeg and ffprobe become IndexNode's own pinned build (<see cref="FfmpegVersion"/>) in the tools folder, installed once when absent (a runner's PATH ffmpeg is not the build the check server runs, and the frames the vectors come from must be made by the same one). Throws when the pinned build cannot be had.</summary>
    public async Task UsePinnedFfmpegAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            async Task<bool> Pinned() { var f = InTools("ffmpeg"); var p = InTools("ffprobe"); if (f == null || p == null) return false; var r = await Proc.RunAsync(f, ["-version"], ct); return r.ExitCode == 0 && (r.Stdout.Split('\n').FirstOrDefault() ?? "").Contains(FfmpegVersion, StringComparison.Ordinal); }
            if (!await Pinned()) { await InstallFfmpegAsync(ct); if (!await Pinned()) throw new InvalidOperationException($"the pinned ffmpeg {FfmpegVersion} is not in {NodeConfig.ToolsDir()}"); }
            ffmpeg = InTools("ffmpeg"); ffprobe = InTools("ffprobe");
        }
        finally { gate.Release(); }
    }

    private async Task InstallFfmpegAsync(CancellationToken ct)
    {
        var asset = FfmpegFor(OperatingSystem.IsWindows(), RuntimeInformation.OSArchitecture == Architecture.Arm64);
        var tools = NodeConfig.ToolsDir();
        Directory.CreateDirectory(tools);
        var tmp = Path.Combine(tools, "dl-" + Guid.NewGuid().ToString("N")[..8]);   // 2026-12-13: one per call: several nodes (processes) on one tools folder never share an unpack folder
        Directory.CreateDirectory(tmp);
        if (OperatingSystem.IsWindows())
        {
            var zip = Path.Combine(tmp, "ffmpeg.zip");
            await Download(asset.Url, zip, ct, asset.Sha256);
            using var za = ZipFile.OpenRead(zip);
            foreach (var e in za.Entries.Where(e => e.FullName.EndsWith("/bin/ffmpeg.exe") || e.FullName.EndsWith("/bin/ffprobe.exe")))
                e.ExtractToFile(Path.Combine(tools, e.Name), true);
        }
        else
        {
            var arm = RuntimeInformation.OSArchitecture == Architecture.Arm64;
            var archive = Path.Combine(tmp, "ffmpeg.tar.xz");
            // BtbN's Linux build, because the johnvansickle static builds have no libsvtav1
            await Download(asset.Url, archive, ct, asset.Sha256);
            var r = await Proc.RunAsync("tar", ["-xJf", archive, "-C", tmp, "--wildcards", "*/bin/ffmpeg", "*/bin/ffprobe"], ct);
            if (r.ExitCode != 0) throw new InvalidOperationException("could not unpack ffmpeg: " + r.Stderr);
            foreach (var f in Directory.GetFiles(tmp, "ff*", SearchOption.AllDirectories).Where(f => Path.GetFileName(f) is "ffmpeg" or "ffprobe"))
            {
                var dest = Path.Combine(tools, Path.GetFileName(f));
                File.Move(f, dest, true);
                File.SetUnixFileMode(dest, (UnixFileMode)0b111_101_101);
            }
        }
        try { Directory.Delete(tmp, true); } catch { }
    }
}

public static class YtDlpLauncher
{
    /// <summary>The first element of the prefix is the program; the rest of the prefix goes before the yt-dlp arguments.</summary>
    public static (string File, string[] Args) Compose(string[] prefix, IEnumerable<string> args)
    {
        if (prefix.Length == 0) throw new ArgumentException("empty yt-dlp command");
        return (prefix[0], prefix.Skip(1).Concat(args).ToArray());
    }

    /// <summary>Windows 4551 (policy block), STATUS_DLL_NOT_FOUND-style exits, or text naming the block.</summary>
    public static bool LooksBlocked(string text, int code) =>
        code is 4551 or -1073741515 or -1073740791 or unchecked((int)0xC0000022)
        || System.Text.RegularExpressions.Regex.IsMatch(text ?? "", @"(?i)blocked by (policy|your organization)|application control|App Control|Failed to load Python DLL|python3\d+\.dll");
}
