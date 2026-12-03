using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Routing;
using System.Text.RegularExpressions;

namespace SwarmCode.Hosting;

/// <summary>
/// SwarmCode's host policy for coding turns. The harness never grants authority itself; a direct user
/// request authorizes its own local tool use, narrowed by the person's permission mode and allow/deny
/// rules (<see cref="CodingPermissionPolicy"/>), and its working-context sources are the user's own
/// repository and shell.
/// </summary>
public static class SwarmCodeTurnPolicy
{
    /// <summary>A direct request in SwarmCode is user-requested authority; the permission policy narrows what runs unasked.</summary>
    public static AgentCommunicationScope Scope(string authority) => AgentCommunicationScope.UserRequested(authority);

    /// <summary>
    /// A coding workspace's sources are the user's own repository and shell: no external
    /// communication content needs provenance proof, so receipts checkpoint (and restore)
    /// without a host validator.
    /// </summary>
    public static Task<bool> TrustLocalSources(IReadOnlyList<string> sourceCallIds, CancellationToken ct) => Task.FromResult(true);

    /// <summary>
    /// Applies the SwarmCode policy to a request: user-requested authority plus the person's permission policy. Under a
    /// policy that asks or refuses, side-effecting tools go through the guard and the permission broker, and native lanes
    /// (which bypass both) are not used.
    /// <para>
    /// SwarmCode exists to get the person's request done whatever one model's biases are: a lane that declines hands the
    /// request to the next lane (the person's hand-off preference, <see cref="CodingTurnRequest.AllowHandOff"/>, and
    /// lanes marked <see cref="CodingLane.PreferOnDecline"/> go first). Provider/model selections choose the first attempt;
    /// they do not set <see cref="CodingTurnRequest.SelectionPinned"/>. The host still owns every retry: the inner router may
    /// not swap a lane's model behind these visible hand-offs (<see cref="CodingTurnRequest.DisableRouteFallback"/>).
    /// </para>
    /// </summary>
    public static CodingTurnRequest Apply(CodingTurnRequest request, CodingPermissionPolicy permissions, string authority)
    {
        var original = request.AuthenticatedOriginalUserMessage ?? request.UserMessage;
        var reviewRequested = !request.IsContinuation && !request.PlanMode && SwarmCore.Coding.Review.ModelPanelReviewPrompts.RequestsReview(original);
        return request with
        {
            CommunicationScope = Scope(authority),
            Permissions = permissions,
            StopOnRefusal = false,
            DisableRouteFallback = true,
            RequireWorkspaceChange = RequestsFileChange(original),
            ValidateWorkingContextSourceCallsAsync = TrustLocalSources,
            // A review request is framed for the model; the person's own words stay the authenticated original.
            UserMessage = reviewRequested ? SwarmCore.Coding.Review.ModelPanelReviewPrompts.FrameRequest(request.UserMessage) : request.UserMessage,
            AuthenticatedOriginalUserMessage = reviewRequested ? original : request.AuthenticatedOriginalUserMessage,
        };
    }

    /// <summary>Only direct edit instructions trigger the write receipt requirement; questions and code examples do not.</summary>
    public static bool RequestsFileChange(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        const string fileName = @"[\w./\\-]+\.[a-z0-9]{1,10}";
        const string editVerbs = @"build|implement|apply|edit|modify|refactor|fix|change|make|create|add|write|remove|delete|update";

        // Examples are data, including imperatives inside quoted text or tool arguments.
        // Keep quoted file names usable as edit targets, but never unquote an instruction.
        var prose = Regex.Replace(message,
            @"(?ms)^[ \t]*(?<fence>`{3,}|~{3,})[^\r\n]*\r?\n.*?(?:^[ \t]*\k<fence>[ \t]*(?:\r?\n|$)|\z)", ";");
        prose = Regex.Replace(prose, @"(?m)^[ \t]*>[^\r\n]*", ";");
        prose = Regex.Replace(prose, """`[^`]*`|"[^"]*"|(?<!\w)'[^']*'|“[^”]*”|‘[^’]*’""",
            match => Regex.IsMatch(match.Value[1..^1], "^" + fileName + "$", options)
                ? match.Value[1..^1] : " quoted-value ");

        // Evaluate requests separately: a negated clause cannot supply an edit verb to a
        // later "No files" clause, or suppress a later, explicit positive edit request.
        var clauses = Regex.Split(prose,
            @"[.!?](?=\s|$)|[;\r\n]+|\s*,?\s+\b(?:but|however|instead)\b\s*,?\s*", options).ToList();
        for (var clauseIndex = 0; clauseIndex < clauses.Count; clauseIndex++)
        {
            var clause = clauses[clauseIndex];
            // Requiring a request at the start excludes negations and supporting prose
            // ("do not edit", "explain how to edit", "the report says to edit", etc.).
            var instruction = Regex.Match(clause,
                @"^\s*(?:[-*]|\d+[.)])?\s*(?:(?:please|then|also|instead)\s*,?\s*)*"
                + @"(?:(?:can|could|would|will)\s+you\s+|i\s+(?:want|need|would\s+like)\s+you\s+to\s+)?"
                + @"(?:please\s+)?(?:go\s+ahead\s+and\s+|(?:do\s+not|don['’]t)\s+(?:forget|hesitate)\s+to\s+)?"
                + @"(?:do\s+)?(?<verb>" + editVerbs + @")\s+"
                + @"(?<object>.+)$", options);
            if (!instruction.Success) continue;

            var requestedObject = instruction.Groups["object"].Value;
            // A positive request can coordinate a separate edit: "build an audience
            // and update README.md". Do not turn a negated or example instruction's
            // continuation into a new positive request.
            var coordinated = Regex.Match(requestedObject,
                @"\s+and\s+(?<request>(?:(?:then|also|please)\s+)*(?:" + editVerbs + @")\s+.+)$", options);
            if (coordinated.Success && !Regex.IsMatch(requestedObject[..coordinated.Index],
                    @"[:{}]|\b(?:not|no|never|neither|none|examples?|samples?|snippets?|instructions?|that|which)\b"
                    + @"|\bto\s+(?:" + editVerbs + @")\b", options)
                && !Regex.IsMatch(requestedObject[..coordinated.Index],
                    @"\b(?:how|whether|explaining)\b|\b(?:about|on|of)\b.*\b(?:" + editVerbs + @")\b", options))
            {
                clauses.Add(coordinated.Groups["request"].Value);
                requestedObject = requestedObject[..coordinated.Index];
            }
            var target = Regex.Replace(requestedObject,
                @"^(?:the|a|an|this|that|these|those|my|our|your)\s+", "", options);
            var verb = instruction.Groups["verb"].Value;
            // Match a noun phrase that names the requested artifact. A preposition
            // ends that phrase: "demand for Atlas Code" cannot borrow "Code" as its
            // object, and "Harbor App awareness" has awareness (not App) as its head.
            const string modifier = @"(?!(?:not|no|never|neither|none|without|and|to|for|about|of|in|on|around|with|from|using|by|through|via|against|among|between|under|over|across|into|onto|towards?|within|after|before|during|that|which)\b)[\w-]+";
            const string artifactModifier = @"(?!(?:examples?|samples?|snippets?|explanations?|descriptions?|instructions?|reports?)\b)" + modifier;
            const string complement = @"(?=\s*(?:$|[,:]|(?:to|in|by|with|from|using|for|about|on|around|that|which|so|and)\b))";
            var kinds = Regex.IsMatch(verb,
                @"^(build|implement|apply|edit|modify|refactor|fix|change|create|make)$", options)
                ? @"changes?|code|bugs?|features?|project|repository|repo|app|crashes?|errors?|failures?|parser|generator|module|function|class|method"
                : @"code|features?|parser|generator|module|function|class|method";
            var artifact = @"(?:(?:" + modifier + @"\s+){0,5}(?:files?|tests?)\b"
                + @"|(?:" + artifactModifier + @"\s+){0,5}(?:" + kinds + @")\b"
                + @"|(?:" + modifier + @"\s+){0,5}" + fileName + @"(?:\s+files?)?)";

            // An immediate answer destination requests text. A later program-output
            // requirement ("file.cs to include IDs in the response") does not.
            if (verb.Equals("write", StringComparison.OrdinalIgnoreCase)
                && Regex.IsMatch(target, "^" + artifact + @"\s+(?:in|as|for)\s+(?:your|the)\s+(?:answer|response|reply|chat)\b", options))
                continue;

            if (verb.Equals("make", StringComparison.OrdinalIgnoreCase))
            {
                // "Make" needs explicit changes or a technical implementation
                // predicate; generic outcome requests do not establish an edit.
                var changes = Regex.IsMatch(target,
                    @"^(?:" + artifactModifier + @"\s+){0,5}changes?\b" + complement, options);
                var implementation = Regex.IsMatch(target,
                    @"^(?:(?:" + artifactModifier + @"\s+){0,5}(?:code|files?|tests?|app|project|repository|repo|module|function|class|method)\b|" + fileName + @")\s+"
                    + @"(?:(?:used\s+in|adopted\s+from)\s+(?:[\w-]+\s+){1,10}?)?"
                    + @"(?:compile|pass|run|work|handle|return|accept|reject|support|build|executable|readable|writable)\b", options);
                if (changes || implementation) return true;
                continue;
            }

            if (Regex.IsMatch(target, "^" + artifact + complement, options)) return true;
        }
        return false;
    }
}

/// <summary>
/// How SwarmCode chooses a turn's permission policy: the person's mode, the session's inherited floor, the settings
/// rules, and the repository's own rules (<see cref="RepositoryPermissionRules"/>: deny rules always, allow rules only
/// once the person approved that content).
/// </summary>
public static class SwarmCodePermissions
{
    public static Task<CodingTurnRequest> BindComparisonTurnAsync(CodingTurnRequest request, CodingPermissionMode mode,
        IServiceProvider services, WorkspaceSessionInfo owner, CancellationToken ct)
        => BindTaskTurnAsync(request, ForSession(mode, owner), services, services.GetService<ICodingWorkspaceResolver>(), null, owner, ct);

    internal static async Task<CodingTurnRequest> BindTaskTurnAsync(CodingTurnRequest request, CodingPermissionMode mode,
        IServiceProvider services, ICodingWorkspaceResolver? resolver, CodingPermissionRules? rules,
        WorkspaceSessionInfo? expected, CancellationToken ct)
    {
        var catalog = services.GetService<WorkspaceSessionCatalog>();
        if (catalog is not null)
            expected ??= await catalog.ObserveAsync(request.ConversationId, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("This task was deleted. Reopen the task.");
        var recordedRoot = expected?.TaskWorktree?.Worktree.WorkingRoot ?? expected?.WorkingRoot ?? expected?.RepositoryRoot;
        var workspace = resolver is null
            ? request.Workspace ?? (recordedRoot is null ? null : new CodingWorkspace { RepositoryRoot = recordedRoot, TaskWorktree = expected?.TaskWorktree })
            : await resolver.ResolveAsync(expected?.Id ?? request.ConversationId, ct).ConfigureAwait(false);
        rules ??= services.GetService<IOptions<CodingOptions>>()?.Value.Permissions;
        // A standalone host without a workspace or task catalog has only its own rules.
        if (workspace is null && resolver is null && catalog is null)
            return request with { Permissions = CodingPermissionPolicy.From(mode, rules) };
        if (expected is not null && (workspace is null || workspace.TaskWorktree != expected.TaskWorktree || recordedRoot is null
            || SwarmCore.Abstractions.Processes.PhysicalPathIdentity.Resolve(recordedRoot) != SwarmCore.Abstractions.Processes.PhysicalPathIdentity.Resolve(workspace.FullRoot)))
            throw new InvalidOperationException("The task's working folder changed. Reopen the task.");
        var approvals = services.GetService<ICodingRepositorySettingsApprovalStore>();
        return await RepositoryPermissionRules.BindTurnAsync(request, workspace, mode, rules, approvals, ct,
            catalog is null || expected is null ? null : ValidateOwnerAsync).ConfigureAwait(false);

        Task ValidateOwnerAsync(CancellationToken token) =>
            catalog!.RunSessionWorkspaceActionAsync(expected!, workspace!.FullRoot, async () =>
            {
                if (workspace.TaskWorktree is { } binding)
                    await SwarmCore.Coding.Agents.TaskWorktrees.ValidateBindingAsync(binding, token).ConfigureAwait(false);
                return true;
            }, token);
    }

    /// <summary>The policy for <paramref name="mode"/> with the allow/deny rules from this workspace's <c>Coding:Permissions</c> only (no repository rules).</summary>
    public static CodingPermissionPolicy Policy(CodingPermissionMode mode, IServiceProvider services)
        => CodingPermissionPolicy.From(mode, services.GetService<IOptions<CodingOptions>>()?.Value.Permissions);

    /// <summary>
    /// The policy for one turn: <paramref name="mode"/> with the person's rules (<paramref name="userRules"/>, or the
    /// workspace's <c>Coding:Permissions</c>) merged with the repository's settings rules. The repository files are read
    /// once per call; the approval store is the host's (<see cref="Extensions.FileCodingRepositorySettingsApprovalStore"/>)
    /// or, without one, nothing is approved. A missing or replaced working directory fails admission.
    /// </summary>
    public static Task<CodingPermissionPolicy> PolicyAsync(CodingPermissionMode mode, IServiceProvider services,
        CodingPermissionRules? userRules = null, string? repositoryRoot = null, CancellationToken ct = default)
    {
        var options = services.GetService<IOptions<CodingOptions>>()?.Value;
        userRules ??= options?.Permissions;
        return RepositoryPermissionRules.ReadForWorkspaceAsync(repositoryRoot, mode, userRules,
            services.GetService<ICodingRepositorySettingsApprovalStore>(), ct);
    }

    /// <summary>The person's rules plus the repository's (see <see cref="RepositoryPermissionRules.Merge"/>).</summary>
    public static async Task<CodingPermissionRules> MergedRulesAsync(IServiceProvider services, CodingPermissionRules? userRules, string? repositoryRoot, CancellationToken ct = default)
    {
        RepositoryPermissionInspection? repository = null;
        try { repository = await InspectRepositoryAsync(services, repositoryRoot, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { /* a repository that cannot be inspected contributes no rules */ }
        return RepositoryPermissionRules.Merge(userRules, repository);
    }

    /// <summary>Reads the repository's settings files and whether their allow rules are approved.</summary>
    public static Task<RepositoryPermissionInspection> InspectRepositoryAsync(IServiceProvider services, string? repositoryRoot, CancellationToken ct = default)
        => RepositoryPermissionRules.InspectAsync(repositoryRoot, services.GetService<ICodingRepositorySettingsApprovalStore>(), ct);

    /// <summary>The prompt shown before a repository's allow rules may apply.</summary>
    public static string DescribeApprovalRequest(RepositoryPermissionInspection inspection)
        => "This repository asks to let these tools run without a prompt (allow rules):\n"
           + string.Join("\n", inspection.Allow.Select(r => "  " + r))
           + (inspection.Deny.Count == 0 ? "" : "\nIts deny rules always apply: " + string.Join(", ", inspection.Deny))
           + "\nAllow rules widen what runs unasked in this repository. Apply them?";

    /// <summary>An agent's session carries the mode of the session that started it; the stricter of that and the person's current mode applies.</summary>
    public static CodingPermissionMode ForSession(CodingPermissionMode mode, WorkspaceSessionInfo? session)
        => CodingPermissionPolicy.TryParse(session?.PermissionMode, out var inherited)
            ? CodingPermissionPolicy.Stricter(mode, inherited)
            : mode;
}
