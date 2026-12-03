namespace SwarmCode;

/// <summary>Hand-rolled command-line parsing (no System.CommandLine).</summary>
public sealed class CliOptions
{
    public string? Repo { get; private set; }
    public string? Lane { get; private set; }
    public string? Prompt { get; private set; }
    public bool PromptMode { get; private set; }
    public bool Json { get; private set; }
    public bool Yes { get; private set; }
    public bool NoHandOff { get; private set; }
    /// <summary>Explicitly force the shared Context Engine on or off for this run (overrides saved preferences for A/B testing).</summary>
    public bool? ContextEngine { get; private set; }
    /// <summary>Temporary session: personal memory is neither read nor written.</summary>
    public bool Temporary { get; private set; }
    public bool ListLanes { get; private set; }
    public bool ListModels { get; private set; }
    /// <summary>Install a subscription coding CLI (claude, codex, gemini-cli, grok-build) and exit.</summary>
    public string? InstallCli { get; private set; }
    public bool ShowThinking { get; private set; }
    public bool McpServer { get; private set; }
    public string? ServeTask { get; private set; }
    public bool CreateTask { get; private set; }
    public bool PreviewTask { get; private set; }
    public Guid? CreationOperation { get; private set; }
    public string? StartingBranch { get; private set; }
    public string? BaseCommit { get; private set; }
    public string? ExistingCheckout { get; private set; }
    public string? McpHttpServer { get; private set; }
    /// <summary>Private credential-free callback for a native Claude attention checkpoint.</summary>
    public string? GoalMessageHook { get; private set; }
    /// <summary>Conversation id to open under measurement (diagnostics; prints a JSON report).</summary>
    public string? BenchOpen { get; private set; }
    /// <summary>Profile id whose working-context checkpoint the benchmark restores.</summary>
    public string? Profile { get; private set; }
    /// <summary>Continue the most recent session of this repository.</summary>
    public bool Continue { get; private set; }
    /// <summary>Resume one session by id (or a unique id prefix).</summary>
    public string? Resume { get; private set; }
    /// <summary>Permission mode for the turns: auto (default), ask-risky, ask.</summary>
    public string? PermissionMode { get; private set; }
    /// <summary>Exact model id to run the lane with (the lane's provider stays).</summary>
    public string? Model { get; private set; }
    /// <summary>Start in plan mode: investigate read-only and propose a plan first.</summary>
    public bool Plan { get; private set; }
    /// <summary>Extra instructions appended to the coding system prompt for this run.</summary>
    public string? AppendSystemPrompt { get; private set; }
    /// <summary>Model iterations per lane attempt (0 = configured default).</summary>
    public int MaxTurns { get; private set; }
    public bool Version { get; private set; }
    public bool Help { get; private set; }
    public string? Error { get; private set; }

    public static CliOptions Parse(string[] args)
    {
        var o = new CliOptions();
        if (args.Contains("--create-task") || args.Contains("--preview-task")) return ParseCreation(args, o);
        if (args.Contains("--serve") || args.Contains("--task"))
        {
            // Isolate control mode from prompt/permission overrides and exclusive helper modes.
            if (args.Length != 5 || args.Count(a => a == "--serve") != 1 || args.Count(a => a == "--repo") != 1
                || args.Count(a => a == "--task") != 1) { o.Error = "Use --serve --repo <checkout> --task <exact-id>."; return o; }
            var repo = Array.IndexOf(args, "--repo") + 1;
            var task = Array.IndexOf(args, "--task") + 1;
            if (repo >= args.Length || task >= args.Length || args[repo].StartsWith("--")
                || !SwarmCode.Hosting.StorageIds.IsValid(args[task]) || args[task].StartsWith("--"))
            { o.Error = "Provide the task's saved ID and checkout."; return o; }
            o.Repo = args[repo];
            o.ServeTask = args[task];
            return o;
        }
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "-h" or "--help" or "-?":
                    o.Help = true;
                    break;
                case "--version":
                    o.Version = true;
                    break;
                case "--repo":
                    if (!TakeValue(args, ref i, arg, o, out var repo)) return o;
                    o.Repo = repo;
                    break;
                case "--lane":
                    if (!TakeValue(args, ref i, arg, o, out var lane)) return o;
                    o.Lane = lane;
                    break;
                case "-p" or "--prompt":
                    o.PromptMode = true;
                    // The text is optional: with no value, -p reads the prompt from stdin.
                    if (i + 1 < args.Length && !(args[i + 1].StartsWith('-') && args[i + 1].Length > 1 && IsKnownFlag(args[i + 1])))
                        o.Prompt = args[++i];
                    break;
                case "--json":
                    o.Json = true;
                    break;
                case "--yes" or "-y":
                    o.Yes = true;
                    break;
                case "--no-handoff":
                    o.NoHandOff = true;
                    break;
                case "--context-engine":
                    if (o.ContextEngine == false) { o.Error = "Use either --context-engine or --no-context-engine, not both."; return o; }
                    o.ContextEngine = true;
                    break;
                case "--no-context-engine":
                    if (o.ContextEngine == true) { o.Error = "Use either --context-engine or --no-context-engine, not both."; return o; }
                    o.ContextEngine = false;
                    break;
                case "--temporary":
                    o.Temporary = true;
                    break;
                case "--list-lanes":
                    o.ListLanes = true;
                    break;
                case "--list-models":
                    o.ListModels = true;
                    break;
                case "--install-cli":
                    if (!TakeValue(args, ref i, arg, o, out var installCli)) return o;
                    o.InstallCli = installCli;
                    break;
                case "--show-thinking":
                    o.ShowThinking = true;
                    break;
                case "--mcp-server":
                    o.McpServer = true;
                    break;
                case "--mcp-http-server":
                    if (!TakeValue(args, ref i, arg, o, out var httpServer)) return o;
                    o.McpHttpServer = httpServer;
                    break;
                case "--goal-message-hook":
                    if (!TakeValue(args, ref i, arg, o, out var goalHook)) return o;
                    o.GoalMessageHook = goalHook;
                    break;
                case "--bench-open":
                    if (!TakeValue(args, ref i, arg, o, out var bench)) return o;
                    o.BenchOpen = bench;
                    break;
                case "--profile":
                    if (!TakeValue(args, ref i, arg, o, out var profile)) return o;
                    o.Profile = profile;
                    break;
                case "-c" or "--continue":
                    o.Continue = true;
                    break;
                case "-r" or "--resume":
                    if (!TakeValue(args, ref i, arg, o, out var resume)) return o;
                    o.Resume = resume;
                    break;
                case "--permission-mode":
                    if (!TakeValue(args, ref i, arg, o, out var mode)) return o;
                    if (!SwarmCore.Coding.Permissions.CodingPermissionPolicy.TryParse(mode, out _))
                    {
                        o.Error = $"Unknown permission mode '{mode}'. Use auto, ask-risky or ask.";
                        return o;
                    }
                    o.PermissionMode = mode;
                    break;
                case "--model":
                    if (!TakeValue(args, ref i, arg, o, out var model)) return o;
                    o.Model = model;
                    break;
                case "--plan":
                    o.Plan = true;
                    break;
                case "--append-system-prompt":
                    if (!TakeValue(args, ref i, arg, o, out var append)) return o;
                    o.AppendSystemPrompt = append;
                    break;
                case "--max-turns":
                    if (!TakeValue(args, ref i, arg, o, out var turns)) return o;
                    if (!int.TryParse(turns, out var max) || max <= 0)
                    {
                        o.Error = "--max-turns requires a positive number.";
                        return o;
                    }
                    o.MaxTurns = max;
                    break;
                default:
                    o.Error = $"Unknown argument '{arg}'. Use --help.";
                    return o;
            }
        }
        if (o.Continue && o.Resume is not null)
        {
            o.Error = "Use either --continue or --resume <id>, not both.";
            return o;
        }
        return o;
    }

    private static bool IsKnownFlag(string value) => value is
        "-h" or "--help" or "-?" or "--version" or "--repo" or "--lane" or "-p" or "--prompt" or "--json"
        or "--yes" or "-y" or "--no-handoff" or "--context-engine" or "--no-context-engine" or "--temporary" or "--list-lanes" or "--list-models" or "--install-cli" or "--show-thinking" or "--mcp-server"
        or "--bench-open" or "--profile" or "--mcp-http-server" or "--goal-message-hook" or "-c" or "--continue" or "-r" or "--resume" or "--permission-mode"
        or "--model" or "--plan" or "--append-system-prompt" or "--max-turns";

    private static CliOptions ParseCreation(string[] args, CliOptions o)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var key = args[i];
            if (!seen.Add(key)) { o.Error = $"Duplicate task option {key}."; return o; }
            if (key == "--create-task") { o.CreateTask = true; continue; }
            if (key == "--preview-task") { o.PreviewTask = true; continue; }
            if (key is not ("--repo" or "--from-branch" or "--base" or "--checkout" or "--operation-id")
                || ++i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--"))
            { o.Error = $"Invalid task creation option or missing value for {key}."; return o; }
            var value = args[i];
            switch (key)
            {
                case "--repo": o.Repo = value; break;
                case "--from-branch": o.StartingBranch = value; break;
                case "--base": o.BaseCommit = value; break;
                case "--checkout": o.ExistingCheckout = value; break;
                case "--operation-id":
                    if (Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty) o.CreationOperation = id;
                    else { o.Error = "Use a nonempty UUID for --operation-id."; return o; }
                    break;
            }
        }
        if (o.Repo is null || !Path.IsPathFullyQualified(o.Repo) || o.CreateTask == o.PreviewTask
            || o.PreviewTask && seen.Count != 2 || (o.StartingBranch is null) != (o.BaseCommit is null)
            || o.StartingBranch is not null && (!o.StartingBranch.StartsWith("refs/heads/", StringComparison.Ordinal) || o.ExistingCheckout is not null)
            || o.BaseCommit is { } commit && (commit.Length is not (40 or 64) || !commit.All(char.IsAsciiHexDigit))
            || o.ExistingCheckout is { } checkout && !Path.IsPathFullyQualified(checkout))
            o.Error = "Choose --preview-task or --create-task with --repo <absolute-folder>. For creation select --from-branch <full-ref> --base <commit> or --checkout <absolute-folder>.";
        return o;
    }

    private static bool TakeValue(string[] args, ref int i, string name, CliOptions o, out string value)
    {
        // A missing value must not consume a switch such as --no-handoff as a model id.
        // Other dash-prefixed text remains valid (paths, model ids and prompt instructions).
        if (i + 1 >= args.Length || IsKnownFlag(args[i + 1]))
        {
            o.Error = $"{name} requires a value.";
            value = "";
            return false;
        }
        value = args[++i];
        return true;
    }

    public const string HelpText = """
        Talavine Code - terminal coding agent on the SwarmCore runtime

        Usage: swarmcode [options]

          --repo <path>        repository to work in (default: current directory)
          --preview-task --repo <absolute-folder>
                               list checked branch and checkout choices as JSON
          --create-task --repo <absolute-folder> [--operation-id <UUID>]
                               save a local task and print its ID, binding and effective checkout
                               add --from-branch <refs/heads/name> --base <commit> for a new worktree
                               or --checkout <registered-path> for an existing checkout
                               reuse the operation ID after a lost reply; use --serve to start controls
          --serve --repo <checkout> --task <exact-id>
                               serve one saved task to authenticated local clients. Ctrl+C or
                               the host console command shutdown drains work and closes the owner.
          --lane <name>        lane to start on (default: configured default lane)
          --model <id>         exact model id for the lane (the lane's provider stays)
          -p, --prompt <text>  non-interactive: run one turn, print the final text, exit
                               (0 = accepted or explicitly unverified answer, 1 = failed/stopped)
                               reads stdin when text is omitted; blank text is rejected
                               preserves decoded text, whitespace and line endings
                               configured host checks must pass
                               automatically approves host permission prompts
                               for interactive approval, omit -p and --yes and choose
                               --permission-mode ask-risky or --permission-mode ask
          -c, --continue       continue the most recent session of this repository
          -r, --resume <id>    resume a session by id (or a unique id prefix); /sessions lists them
          --json               print every turn event as one JSON line on stdout
          --yes, -y            auto-approve host permission prompts (also enabled by -p)
          --permission-mode <m> auto (default), ask-risky (ask before commands, pushes, browser,
                               desktop and app actions) or ask (ask before every side effect)
          --plan               start in plan mode: investigate read-only and propose a plan first
          --max-turns <n>      model iterations per lane attempt (default: configured limit)
          --append-system-prompt <text>  extra instructions for the agent in this run
          --no-handoff         do not continue on another lane when a lane refuses
          --context-engine     force the shared Context Engine on for this run (overrides saved preference)
          --no-context-engine  turn the shared Context Engine off for this run (clean A/B baseline)
          --temporary          temporary session: personal memory is neither read nor written
          --show-thinking      show model reasoning (dim)
          --list-lanes         discover current lanes (bounded metadata requests), print and exit
          --list-models        probe providers, print availability and models, and exit
          --install-cli <name> install a subscription CLI (claude, codex, gemini-cli, grok-build) and exit
          --mcp-server         run the vault bridge as a stdio MCP server for a native coding agent
                               (started automatically for supported native CLI lanes)
          --mcp-http-server <name> run the host HTTP relay for an existing configured MCP server
          --bench-open <id>    diagnostics: measure opening session <id> from its files and print a
                               JSON report (--profile <guid> selects the checkpoint to restore)
          --version            print the version
          -h, --help           show this help

        Interactive commands: /help /greeting /lanes /lane <name> /install [cli] /login <cli> /model [id|auto] /mode [auto|ask-risky|ask] /models
          /sessions /resume [n|id] /new /clear /plan /approve /goal <objective|status|pause|resume|cancel>
          /compact /cost /status /agents /mcp /hooks /permissions
          /undo /review <text> /export [path] /init /keys /key <provider|brave> [value]
          /secret [--site <host>] <name> [value] /secrets /forget <name> /import-passwords <csv> /quit
        Prefix a message with @<lane> to run that one message on a specific lane; @path/to/file attaches a file.
        Environment: SWARMCODE_HOME (data dir), NO_COLOR, SWARMCODE_<Section>__<Key> overrides.
        """;
}
