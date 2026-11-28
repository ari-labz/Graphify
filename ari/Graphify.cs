[Plugin("Graphify", "Maps a project's code into a graph with Graphify (by Safi Shamsi and contributors), so Ari can see how the code fits together, find where something is and what depends on it, without reading every file. The code is read on this machine only; nothing is sent anywhere.")]
public class GraphifyPlugin : ScriptPlugin
{
    /// <summary>This plugin's version: it installs Graphify from the same release of this fork (tag ari-v{version}), so the plugin and the
    /// Graphify code it runs always match. Changing it reinstalls Graphify on the next start.</summary>
    internal const string PluginVersion = "1.0.0";
    /// <summary>The upstream Graphify release the fork's snapshot is taken from.</summary>
    internal const string GraphifyVersion = "0.9.118";
    internal const string Source = "https://github.com/ari-labz/Graphify/archive/refs/tags/ari-v" + PluginVersion + ".zip";

    public override IReadOnlyList<PluginAction> Actions { get; } =
    [
        new("reinstall", "Reinstall Graphify", "Set Graphify's Python environment up again from scratch.", Confirm: true),
        new("clear", "Forget the maps", "Delete every project's saved map; each is rebuilt the next time Ari needs it.", Confirm: true),
    ];

    protected override Task OnStart()
    {
        StatusText = GraphifyRun.Installed ? $"Ready · Graphify {GraphifyVersion}" : "Setting up Graphify (one time)…";
        _ = Task.Run(async () =>
        {
            try { await GraphifyRun.Ensure(); StatusText = $"Ready · Graphify {GraphifyVersion}"; }
            catch (Exception e) { StatusText = "Couldn't set Graphify up: " + e.Message; }
        });
        return Task.CompletedTask;
    }

    protected override async Task<string> OnAction(string key)
    {
        switch (key)
        {
            case "reinstall":
                try { Directory.Delete(GraphifyRun.Venv, true); } catch { }
                await GraphifyRun.Ensure();
                StatusText = $"Ready · Graphify {GraphifyVersion}";
                return "Graphify is set up again.";
            case "clear":
                try { Directory.Delete(GraphifyRun.MapsFolder, true); } catch { }
                return "Every saved map is gone; each project is mapped again when Ari next asks.";
            default:
                return "Unknown action.";
        }
    }
}

/// <summary>Runs Graphify: its own Python environment (made once, from a Python 3.12 ARI downloads for it, with Graphify installed from this fork's
/// release), and a map per project kept in
/// ARI's data folder, never inside the project. Only the code-only, local path is used: no model, no API key, no query log.</summary>
internal static class GraphifyRun
{
    private static readonly SemaphoreSlim SetupGate = new(1, 1);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> BuildGates = new();

    internal static string Venv       => Path.Combine(Paths.AppData, "venvs", "graphify");
    internal static string MapsFolder => Path.Combine(Paths.PersistentData, "Graphify");
    private  static string Exe        => Path.Combine(Venv, OperatingSystem.IsWindows() ? @"Scripts\graphify.exe" : "bin/graphify");
    private  static string Python     => Path.Combine(Venv, OperatingSystem.IsWindows() ? @"Scripts\python.exe" : "bin/python");
    // Graphify needs Python 3.11.5 to 3.14; ARI downloads and keeps this exact version for it.
    private const string PythonVersion = "3.12";
    private  static string Marker     => Path.Combine(Venv, ".ari-graphify-" + GraphifyPlugin.PluginVersion);

    internal static bool Installed => File.Exists(Marker);

    // Folders never worth mapping or watching for changes.
    private static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase)
        { ".git", ".ariproject", ".git-ari-hidden", "node_modules", "bin", "obj", "dist", "build", "devbuild", "graphify-out", ".venv", "venv", "__pycache__" };

    internal static async Task Ensure()
    {
        if (Installed) return;
        await SetupGate.WaitAsync();
        try
        {
            if (Installed) return;
            Directory.CreateDirectory(Path.GetDirectoryName(Venv)!);
            if (!File.Exists(Python)) await Exec(await PythonRuntime.Ensure(PythonVersion), ["-m", "venv", Venv], null, 300);
            var (code, _, err) = await Exec(Python, ["-m", "pip", "install", "-q", "--disable-pip-version-check", $"graphifyy[mcp] @ {GraphifyPlugin.Source}"], null, 900);
            // The fork's release not published (or unreachable): the same upstream version from PyPI still works, without the fork's fixes.
            if (code != 0)
                (code, _, err) = await Exec(Python, ["-m", "pip", "install", "-q", "--disable-pip-version-check", $"graphifyy[mcp]=={GraphifyPlugin.GraphifyVersion}"], null, 900);
            if (code != 0) throw new Exception("pip couldn't install Graphify: " + Last(err));
            foreach (string old in Directory.GetFiles(Venv, ".ari-graphify-*")) File.Delete(old);
            File.WriteAllText(Marker, DateTime.UtcNow.ToString("O"));
        }
        finally { SetupGate.Release(); }
    }

    /// <summary>Where a project's map lives: one folder per project path, in ARI's data folder.</summary>
    internal static string MapFolder(string project)
    {
        string id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(project).TrimEnd('/', '\\')))).ToLowerInvariant()[..16];
        return Path.Combine(MapsFolder, id);
    }

    internal static string GraphFile(string project) => Path.Combine(MapFolder(project), "graphify-out", "graph.json");

    /// <summary>Makes sure the project has a map that isn't older than its code, building or refreshing it if needed. Returns a line saying what
    /// was done, or throws with the reason it couldn't.</summary>
    internal static async Task<string> EnsureMap(string project, CancellationToken ct)
    {
        await Ensure();
        if (!Directory.Exists(project)) throw new Exception($"{project} isn't a folder.");
        SemaphoreSlim gate = BuildGates.GetOrAdd(MapFolder(project), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            string graph = GraphFile(project);
            // The map is rebuilt when the code changed, or when what is left out of it changed (a new submodule, a fix to the rules).
            List<string> excludes = Excludes(project);
            string stamp  = MapFormat + "\n" + string.Join("\n", excludes);
            string format = Path.Combine(MapFolder(project), ".ari-map");
            bool fresh = File.Exists(graph) && File.Exists(format) && File.ReadAllText(format) == stamp && NewestChange(project) <= File.GetLastWriteTimeUtc(graph);
            if (fresh) return "";
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Directory.CreateDirectory(MapFolder(project));
            List<string> args = ["extract", project, "--code-only", "--out", MapFolder(project)];
            foreach (string ex in excludes) { args.Add("--exclude"); args.Add(ex); }
            var (code, output, err) = await Exec(Exe, args, project, 600);
            if (code != 0 || !File.Exists(graph)) throw new Exception("Graphify couldn't map the project: " + Last(err.Length > 0 ? err : output));
            (int nodes, int edges) = Prune(graph);
            File.SetLastWriteTimeUtc(graph, DateTime.UtcNow);
            File.WriteAllText(format, stamp);
            return $"(Mapped the project in {sw.Elapsed.TotalSeconds:0}s: {nodes} nodes, {edges} edges.)";
        }
        finally { gate.Release(); }
    }

    // Bumped when what the plugin does to a map changes, so maps made the old way are rebuilt.
    private const string MapFormat = "3";

    // A line this long only appears in minified or generated files, which are never worth mapping.
    private const int MinifiedLine = 2000;
    private static readonly HashSet<string> CodeExt = new(StringComparer.OrdinalIgnoreCase) { ".js", ".mjs", ".cjs", ".ts", ".css", ".cs", ".py", ".java", ".go", ".rs", ".c", ".cpp", ".h" };

    /// <summary>What not to map: git submodules (someone else's code) and minified files. Graphify already skips what .gitignore lists.</summary>
    internal static List<string> Excludes(string project)
    {
        List<string> ex = [];
        // ARI's own ignore list for the project, written like .gitignore.
        string ariIgnore = Path.Combine(project, ".ariignore");
        if (File.Exists(ariIgnore))
            foreach (string line in File.ReadAllLines(ariIgnore).Select(l => l.Trim()))
                if (line.Length > 0 && !line.StartsWith('#') && !line.StartsWith('!')) ex.Add(line.TrimStart('/'));
        var stack = new Stack<string>(); stack.Push(project);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            try
            {
                // Submodules are someone else's code. A project can hold several repositories, so every .gitmodules counts, not just the top one.
                string modules = Path.Combine(dir, ".gitmodules");
                if (File.Exists(modules))
                    foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(modules), @"^\s*path\s*=\s*(.+?)\s*$", System.Text.RegularExpressions.RegexOptions.Multiline))
                        ex.Add(Path.GetRelativePath(project, Path.Combine(dir, m.Groups[1].Value)).Replace('\\', '/').TrimEnd('/') + "/");
                List<string> minified = Directory.EnumerateFiles(dir).Where(f => CodeExt.Contains(Path.GetExtension(f)) && IsMinified(f))
                                                 .Select(f => Path.GetRelativePath(project, f).Replace('\\', '/')).ToList();
                // A folder full of minified files is build output: leave the whole folder out, which keeps the command line short.
                if (minified.Count >= 3) { ex.Add(Path.GetRelativePath(project, dir).Replace('\\', '/') + "/"); continue; }
                ex.AddRange(minified);
                foreach (string d in Directory.EnumerateDirectories(dir))
                {
                    string rel = Path.GetRelativePath(project, d).Replace('\\', '/') + "/";
                    if (!Skip.Contains(Path.GetFileName(d)) && !ex.Contains(rel)) stack.Push(d);
                }
            }
            catch { }
        }
        return ex;
    }

    private static bool IsMinified(string file)
    {
        try
        {
            if (new FileInfo(file).Length < MinifiedLine) return false;
            using var r = new StreamReader(file);
            char[] buf = new char[8192]; int run = 0, n;
            while ((n = r.Read(buf, 0, buf.Length)) > 0)
                for (int i = 0; i < n; i++) { if (buf[i] == '\n') run = 0; else if (++run > MinifiedLine) return true; }
        }
        catch { }
        return false;
    }

    /// <summary>Takes out what makes the map noisy: types from outside the project (List, DateTime: no file of their own) and namespaces,
    /// which otherwise top every "most connected" list and crowd out real connections. Returns what is left.</summary>
    private static (int Nodes, int Edges) Prune(string graphFile)
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(graphFile))!.AsObject();
        var nodes = root["nodes"]!.AsArray();
        HashSet<string> drop = [];
        foreach (var n in nodes)
        {
            string src  = n?["source_file"]?.GetValue<string>() ?? "";
            string type = n?["type"] is System.Text.Json.Nodes.JsonValue t && t.TryGetValue(out string? ts) ? ts : "";
            if (src.Length == 0 || type == "namespace") drop.Add(n!["id"]!.GetValue<string>());
        }
        string Id(System.Text.Json.Nodes.JsonNode? e, string k) => e?[k] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue(out string? s) ? s : "";
        var keptNodes = new System.Text.Json.Nodes.JsonArray(nodes.Where(n => !drop.Contains(n!["id"]!.GetValue<string>())).Select(n => n!.DeepClone()).ToArray());
        var links = root["links"]?.AsArray() ?? [];
        var keptLinks = new System.Text.Json.Nodes.JsonArray(links.Where(e => !drop.Contains(Id(e, "source")) && !drop.Contains(Id(e, "target"))).Select(e => e!.DeepClone()).ToArray());
        root["nodes"] = keptNodes; root["links"] = keptLinks;
        File.WriteAllText(graphFile, root.ToJsonString());
        return (keptNodes.Count, keptLinks.Count);
    }

    /// <summary>Graphify's hints are written for its own CLI and MCP server; reworded for Ari's tools.</summary>
    private static string Tidy(string text)
    {
        text = System.Text.RegularExpressions.Regex.Replace(text, @"^Relations: .*\n", "", System.Text.RegularExpressions.RegexOptions.Multiline);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s*Grouped by file:\s*$", "");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"raise the token budget to (\d+) to get all \d+ \(CLI:[^)]*\) or narrow the query \([^)]*\)", "ask again with a bigger budget (up to 6000), or use fewer, more specific words, or code_explain one name");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"^Graph: \S+ \((\d+) nodes\) \| ", "Map: $1 nodes | ");
        text = text.Replace("Retry with path::symbol using one of the paths above", "Ask again with file::name using one of the files above");
        return text;
    }

    /// <summary>Runs a Graphify command against a project's map and returns what it printed.</summary>
    internal static async Task<string> Ask(string project, IEnumerable<string> args, CancellationToken ct)
    {
        string note = await EnsureMap(project, ct);
        var (code, output, err) = await Exec(Exe, [.. args, "--graph", GraphFile(project)], project, 120);
        string text = Tidy((output.Trim().Length > 0 ? output : err).Trim());
        // Graphify prints paths relative to the project; a long answer is cut so it can't flood the context.
        if (text.Length > 12000) text = text[..12000] + "\n… (cut: ask about something narrower)";
        if (code is 3 or 4 && text.Length == 0) text = code == 3 ? "That name matches several things; be more specific." : "Nothing in the map matches that name.";
        return note.Length > 0 ? note + "\n" + text : text;
    }

    /// <summary>The latest time any file in the project changed, skipping folders that are never code.</summary>
    private static DateTime NewestChange(string root)
    {
        DateTime newest = DateTime.MinValue;
        var stack = new Stack<string>(); stack.Push(root);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            try
            {
                newest = Max(newest, Directory.GetLastWriteTimeUtc(dir));   // catches deletions
                foreach (string f in Directory.EnumerateFiles(dir)) newest = Max(newest, File.GetLastWriteTimeUtc(f));
                foreach (string d in Directory.EnumerateDirectories(dir)) if (!Skip.Contains(Path.GetFileName(d))) stack.Push(d);
            }
            catch { }
        }
        return newest;
        static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
    }

    private static async Task<(int Code, string Out, string Err)> Exec(string exe, IEnumerable<string> args, string? cwd, int timeoutSeconds)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string a in args) psi.ArgumentList.Add(a);
        if (cwd is not null) psi.WorkingDirectory = cwd;
        // Local only: no model backend, and no log of what was asked.
        psi.Environment["GRAPHIFY_BACKEND"] = "none";
        psi.Environment["GRAPHIFY_QUERY_LOG_DISABLE"] = "1";
        psi.Environment["NO_COLOR"] = "1";
        psi.Environment["GRAPHIFY_NO_AUTO_REFRESH"] = "1";   // never touch other apps' skill folders
        using var p = System.Diagnostics.Process.Start(psi) ?? throw new Exception("Couldn't start " + exe);
        Task<string> o = p.StandardOutput.ReadToEndAsync(), e = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw new Exception($"Graphify took longer than {timeoutSeconds}s and was stopped."); }
        return (p.ExitCode, await o, await e);
    }

    private static string Last(string s) => string.Join(" ", s.Trim().Split('\n').TakeLast(3)).Trim();
}
