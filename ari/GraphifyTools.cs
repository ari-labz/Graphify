[Tool("code_overview", "Get the shape of the current project's code from its map: how big it is and its most connected parts (the hubs everything else leans on). Use it first when you start on code you don't know, instead of listing folders and opening files. The map is built or refreshed automatically.", Access = ToolAccess.Read, Pinned = true)]
public class CodeOverview : Tool
{
    [Param("How many hubs to list (default 20).", Optional = true)]
    public int Top;

    public override async Task<string> Run()
    {
        int top = Top > 0 ? Math.Min(Top, 60) : 20;
        return await GraphifyRun.Ask(WorkingFolder, ["god-nodes", "--top", top.ToString()], Cancelled)
            + "\n\nNext: code_explain a hub or any class or method by name to see where it is and what it connects to; code_affected to see what depends on something before you change it.";
    }
}

[Tool("code_explain", "Look up a class, method, file or other symbol in the project's code map: where it is (file and line) and what it uses and is used by. Faster and cheaper than searching files when you know a name.", Access = ToolAccess.Read, Pinned = true)]
public class CodeExplain : Tool
{
    [Param("The name, e.g. DreamOrchestrator, DreamOrchestrator.WatchLoop() or a file name. If several things share it, use file::name, e.g. Scripts/Agents/Engram.cs::Engram.RunEngram().")]
    public string Name;

    [Param("List every connection instead of the 20 most important.", Optional = true)]
    public bool All;

    public override async Task<string> Run()
    {
        if (string.IsNullOrWhiteSpace(Name)) return "Give a name to look up.";
        List<string> args = ["explain", Name.Trim()];
        if (All) args.Add("--all");
        return await GraphifyRun.Ask(WorkingFolder, args, Cancelled);
    }
}

[Tool("code_affected", "Find what depends on a class, method or file: everything that calls, uses or inherits it, directly or a step further. Use it before changing something, to know what else might break.", Access = ToolAccess.Read, Pinned = true)]
public class CodeAffected : Tool
{
    [Param("The name of what you plan to change; file::name if several things share it.")]
    public string Name;

    [Param("How many steps back to follow (1-4, default 2).", Optional = true)]
    public int Depth;

    public override async Task<string> Run()
    {
        if (string.IsNullOrWhiteSpace(Name)) return "Give a name to look up.";
        int depth = Depth is >= 1 and <= 4 ? Depth : 2;
        return await GraphifyRun.Ask(WorkingFolder, ["affected", Name.Trim(), "--depth", depth.ToString()], Cancelled);
    }
}

[Tool("code_path", "Find how two parts of the project's code are connected: the shortest chain of calls and references from one to the other.", Access = ToolAccess.Read)]
public class CodePath : Tool
{
    [Param("Where the chain starts, e.g. a class or method name (file::name if several share it).")]
    public string From;

    [Param("Where it ends.")]
    public string To;

    public override async Task<string> Run()
    {
        if (string.IsNullOrWhiteSpace(From) || string.IsNullOrWhiteSpace(To)) return "Give both ends.";
        return await GraphifyRun.Ask(WorkingFolder, ["path", From.Trim(), To.Trim(), "--undirected"], Cancelled);
    }
}

[Tool("code_search", "Search the project's code map with a few words (names, not a full question): finds the matching classes and methods and the code around them, with files and lines. Words are matched against names, so 'dream wake held' works better than 'how does a dream end'.", Access = ToolAccess.Read)]
public class CodeSearch : Tool
{
    [Param("A few name-like words, e.g. 'wake held send'.")]
    public string Words;

    [Param("Most tokens to return (default 1500).", Optional = true)]
    public int Budget;

    public override async Task<string> Run()
    {
        if (string.IsNullOrWhiteSpace(Words)) return "Give some words to search for.";
        int budget = Budget is >= 300 and <= 6000 ? Budget : 1500;
        return await GraphifyRun.Ask(WorkingFolder, ["query", Words.Trim(), "--budget", budget.ToString()], Cancelled);
    }
}
