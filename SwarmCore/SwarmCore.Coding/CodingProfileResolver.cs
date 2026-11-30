using Microsoft.Extensions.Options;
using SwarmCore.Agent.Abstractions;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;
using SwarmCore.Agent.ToolUseEngine;
using SwarmCore.Coding.Prompting;

namespace SwarmCore.Coding;

/// <summary>
/// Single coding profile built from <see cref="CodingOptions"/>; tools come from
/// the capability catalog filtered by the configured enabled ids (empty = all).
/// </summary>
public sealed class CodingProfileResolver(ICapabilityCatalog catalog, IOptions<CodingOptions> options,
    Permissions.ActiveCodingPermissions? activePermissions = null, CallableToolDiscovery? discovery = null) : IProfileResolver
{
    private readonly ToolDescriptor? _discovery = discovery?.Descriptor;

    public Task<ResolvedProfile> ResolveAsync(string conversationId, Guid? explicitProfileId = null, CancellationToken ct = default)
    {
        var o = options.Value;
        if (o.MaxOutputTokens is <= 0)
            throw new ArgumentOutOfRangeException(nameof(CodingOptions.MaxOutputTokens), o.MaxOutputTokens,
                "The model output-token ceiling must be positive when specified.");
        // The running turn's policy (the host's merged user + repository rules) outranks the configured rules; a turn without
        // a policy, or a resolve outside a turn, sees the configured Coding:Permissions.
        var deny = activePermissions?.Get(conversationId)?.Deny ?? o.Permissions.Deny;
        var snapshot = new AgentProfileSnapshot
        {
            Id = o.ProfileId,
            Name = o.ProfileName,
            SystemPrompt = CodingSystemPrompt.Build(o),
            EnabledToolIds = o.EnabledToolIds,
            MaxIterations = o.MaxIterations,
            HardTimeout = o.HardTimeout,
            MaxOutputTokens = o.MaxOutputTokens,
        };
        IReadOnlyList<ToolDescriptor> tools = catalog.All();
        // The API engine can activate search results. Native MCP clients already list their
        // tools through the bridge. Apply the same profile and permission filters to discovery.
        if (!Native.HostToolBridgeScope.Active && _discovery is not null && !tools.Any(t => t.ToolId == _discovery.ToolId))
            tools = [.. tools, _discovery];
        if (o.EnabledToolIds.Count > 0)
        {
            var enabled = new HashSet<string>(o.EnabledToolIds, StringComparer.OrdinalIgnoreCase);
            tools = tools.Where(t => enabled.Contains(t.ToolId)).ToList();
        }
        // API discovery and activation must see only permitted descriptors. The native bridge
        // retains its existing fixed-effect tools and reports their denial at invocation.
        if (deny.Count > 0)
        {
            tools = tools.Where(t => !deny.Any(p => Permissions.CodingPermissionPolicy.Matches(p, t.ToolId))
                || (Native.HostToolBridgeScope.Active && t.SideEffect != ToolSideEffect.ReadOnly && t.ResolveSideEffect is null)).ToList();
            snapshot = snapshot with
            {
                SystemPrompt = snapshot.SystemPrompt + "\n\nThe person turned these tools off (Coding:Permissions:Deny): "
                    + string.Join(", ", deny.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()))
                    + ". Do not try to reach the same effect another way; work without them or say what you need.",
            };
        }
        return Task.FromResult(new ResolvedProfile(snapshot, tools));
    }
}
