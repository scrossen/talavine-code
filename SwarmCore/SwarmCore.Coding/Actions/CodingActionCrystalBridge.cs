using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SwarmCore.Abstractions.Security;
using SwarmCore.Agent.Procedures;
using SwarmCore.Coding.Procedures;

namespace SwarmCore.Coding.Actions;

/// <summary>
/// Bidirectional bridge between Talavine Code Actions and portable Agent Crystals (<c>crystal/0.1</c>).
/// Enforces Zero-Secret validation, lossless <c>Commands -&gt; crystal/0.1</c> compilation,
/// strict <c>crystal/0.1 -&gt; CodingActionDefinition</c> import, and promotion of verified learned procedures.
/// </summary>
public static partial class CodingActionCrystalBridge
{
    public const string ActionExtensionKey = "x-talavine-action";

    private static readonly HashSet<string> HostBoundPlaceholders = new(StringComparer.OrdinalIgnoreCase)
    {
        "repo",
        "workingRoot",
        "branch",
        "defaultBranch",
    };

    [GeneratedRegex(@"\{\{\s*secret\s*:\s*[A-Za-z0-9_][A-Za-z0-9._/\-:]{0,119}\s*\}\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretPlaceholderRegex();

    [GeneratedRegex(@"\{\{\s*secret\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnySecretPlaceholderPrefixRegex();

    [GeneratedRegex(@"\{(?<token>[A-Za-z0-9_:\-]+)\}", RegexOptions.CultureInvariant)]
    private static partial Regex CommandPlaceholderRegex();

    [GeneratedRegex(@"^[a-zA-Z_][a-zA-Z0-9_]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex CrystalParamIdentifierRegex();

    [GeneratedRegex("\"\"\"[\\s\\S]*?\"\"\"", RegexOptions.CultureInvariant)]
    private static partial Regex CSharpRawStringLiteralRegex();

    /// <summary>
    /// Scans an action definition for hardcoded secrets or credentials while allowing <c>{{secret:name}}</c>
    /// vault placeholders in command pipelines and C# scripts.
    /// </summary>
    public static (bool Ok, string? Error) ValidateNoHardcodedSecrets(CodingActionDefinition def)
    {
        ArgumentNullException.ThrowIfNull(def);

        if (ContainsLiteralSecret(def.Name))
            return (false, "Action name appears to contain a hardcoded secret. Remove credentials before saving.");
        if (ContainsLiteralSecret(def.Description))
            return (false, "Action description appears to contain a hardcoded secret. Remove credentials before saving.");
        if (ContainsLiteralSecret(def.Icon))
            return (false, "Action icon appears to contain a hardcoded secret.");

        if (def.Kind == CodingActionKind.Crystal)
        {
            if (string.IsNullOrWhiteSpace(def.CrystalJson))
                return (false, "Crystal action requires a valid crystal/0.1 JSON document.");
            if (!CrystalCodec.TryParse(def.CrystalJson, out _, out var validation))
                return (false, $"Invalid crystal/0.1 document ({validation.FirstFailureCode ?? "schema_invalid"}): {string.Join("; ", validation.Errors)}");
        }
        else if (!string.IsNullOrWhiteSpace(def.CrystalJson))
        {
            if (!CrystalCodec.TryParse(def.CrystalJson, out _, out var validation))
                return (false, $"Invalid crystal/0.1 document ({validation.FirstFailureCode ?? "schema_invalid"}): {string.Join("; ", validation.Errors)}");
        }

        if (def.Steps is { Count: > 0 })
        {
            for (var i = 0; i < def.Steps.Count; i++)
            {
                var step = def.Steps[i];
                if (ContainsLiteralSecret(step.Name))
                    return (false, $"Step {i + 1} name appears to contain a hardcoded secret.");
                if (ContainsLiteralSecret(step.Executable))
                    return (false, $"Step {i + 1} executable appears to contain a hardcoded secret.");
                if (ContainsLiteralSecret(step.WorkingDirectory))
                    return (false, $"Step {i + 1} workingDirectory appears to contain a hardcoded secret.");

                if (step.Arguments is { Count: > 0 })
                {
                    var blankedArgs = new List<string>(step.Arguments.Count);
                    for (var a = 0; a < step.Arguments.Count; a++)
                    {
                        var arg = step.Arguments[a];
                        if (ContainsLiteralSecret(arg))
                            return (false, $"Step {i + 1} argument {a + 1} appears to contain a hardcoded secret. Use {{{{secret:name}}}} instead.");
                        blankedArgs.Add(CredentialPatterns.BlankSecretReferences(arg ?? string.Empty));
                    }

                    if (CredentialPatterns.CredentialArgumentValues(blankedArgs).Count > 0)
                        return (false, $"Step {i + 1} passes a literal credential flag value. Use {{{{secret:name}}}} instead.");
                }

                if (step.Environment is { Count: > 0 })
                {
                    foreach (var (envKey, envVal) in step.Environment)
                    {
                        if (ContainsLiteralSecret(envKey) || ContainsLiteralSecret(envVal))
                            return (false, $"Step {i + 1} environment variable '{envKey}' appears to contain a hardcoded secret. Use {{{{secret:name}}}} instead.");

                        var blankedVal = CredentialPatterns.BlankSecretReferences(envVal ?? string.Empty);
                        if (CredentialPatterns.IsCredentialProperty(envKey) && !string.IsNullOrWhiteSpace(blankedVal))
                            return (false, $"Step {i + 1} environment variable '{envKey}' has a literal value. Reference a vault secret via {{{{secret:name}}}} instead.");
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(def.Script))
        {
            if (ContainsScriptHardcodedSecret(def.Script))
                return (false, "C# action script appears to contain a hardcoded secret or credential literal. Read secrets via await ctx.SecretAsync(\"name\") instead.");
        }

        if (def.Parameters is { Count: > 0 })
        {
            foreach (var p in def.Parameters)
            {
                if (ContainsLiteralSecret(p.Name) || ContainsLiteralSecret(p.Description) || ContainsLiteralSecret(p.DefaultValue))
                    return (false, $"Parameter '{p.Name}' appears to contain a hardcoded secret.");

                if (CredentialPatterns.IsCredentialProperty(p.Name)
                    && !string.IsNullOrWhiteSpace(CredentialPatterns.BlankSecretReferences(p.DefaultValue ?? string.Empty)))
                {
                    return (false, $"Parameter '{p.Name}' cannot store a literal credential default value.");
                }

                if (p.Choices is { Count: > 0 })
                {
                    foreach (var choice in p.Choices)
                    {
                        if (ContainsLiteralSecret(choice))
                            return (false, $"Parameter '{p.Name}' choices appear to contain a hardcoded secret.");
                    }
                }
            }
        }

        return (true, null);
    }

    /// <summary>
    /// Exports a deterministic <see cref="CodingActionKind.Crystal"/> or <see cref="CodingActionKind.Commands"/>
    /// action as a validated, zero-secret portable <c>crystal/0.1</c> document.
    /// </summary>
    public static (CrystalDocument Document, string CanonicalJson) ToPortableCrystal(
        CodingActionDefinition def,
        bool indented = true)
    {
        if (!TryToPortableCrystal(def, out var doc, out var json, out var error, indented))
            throw new InvalidOperationException(error ?? "Action could not be exported as portable crystal/0.1 JSON.");
        return (doc!, json!);
    }

    /// <summary>
    /// Attempts to export a <see cref="CodingActionDefinition"/> as a portable <c>crystal/0.1</c> document.
    /// </summary>
    public static bool TryToPortableCrystal(
        CodingActionDefinition def,
        out CrystalDocument? document,
        out string? canonicalJson,
        out string? error,
        bool indented = true)
    {
        ArgumentNullException.ThrowIfNull(def);
        document = null;
        canonicalJson = null;
        error = null;

        if (def.Kind is CodingActionKind.CSharp or CodingActionKind.BuiltIn)
        {
            error = $"Only deterministic Crystal and Commands actions can be exported as portable crystal/0.1 files ('{def.Name}' is {def.Kind}).";
            return false;
        }

        var (secretOk, secretError) = ValidateNoHardcodedSecrets(def);
        if (!secretOk)
        {
            error = secretError;
            return false;
        }

        if (def.Kind == CodingActionKind.Crystal)
        {
            if (string.IsNullOrWhiteSpace(def.CrystalJson))
            {
                error = "Crystal action is missing its crystal/0.1 definition.";
                return false;
            }
            if (!CrystalCodec.TryParse(def.CrystalJson, out var parsed, out var parseValidation) || parsed is null)
            {
                error = $"Invalid crystal/0.1 definition: {string.Join("; ", parseValidation.Errors)}";
                return false;
            }

            var mergedExtensions = MergeActionExtension(parsed.Extensions, def);
            var refreshed = parsed with { Extensions = mergedExtensions };
            var validation = CrystalCodec.Validate(refreshed);
            if (!validation.IsValid)
            {
                error = $"Exported crystal/0.1 failed validation ({validation.FirstFailureCode}): {string.Join("; ", validation.Errors)}";
                return false;
            }

            document = refreshed;
            canonicalJson = CrystalCodec.Serialize(refreshed, indented);
            return true;
        }

        // CodingActionKind.Commands -> compile into schema-compliant crystal/0.1
        return TryCompileCommandsToCrystal(def, indented, out document, out canonicalJson, out error);
    }

    /// <summary>
    /// Imports a portable <c>crystal/0.1</c> JSON document as a <see cref="CodingActionDefinition"/>
    /// with <see cref="CodingActionKind.Crystal"/>, strictly enforcing schema and Zero-Secret validation.
    /// </summary>
    public static CodingActionDefinition FromPortableCrystal(
        string crystalJson,
        CodingActionScope scope,
        string? overrideId = null)
    {
        if (!TryFromPortableCrystal(crystalJson, scope, overrideId, out var def, out var error))
            throw new InvalidDataException(error ?? "Invalid crystal/0.1 JSON document.");
        return def!;
    }

    /// <summary>
    /// Attempts to import a portable <c>crystal/0.1</c> JSON document as a <see cref="CodingActionDefinition"/>.
    /// </summary>
    public static bool TryFromPortableCrystal(
        string crystalJson,
        CodingActionScope scope,
        string? overrideId,
        out CodingActionDefinition? definition,
        out string? error)
    {
        definition = null;
        error = null;

        if (!CrystalCodec.TryParse(crystalJson, out var doc, out var validation) || doc is null)
        {
            error = $"Invalid crystal/0.1 document ({validation.FirstFailureCode ?? "schema_invalid"}): {string.Join("; ", validation.Errors)}";
            return false;
        }

        var id = CodingActionIds.Normalize(overrideId ?? doc.Slug);
        if (id is null)
        {
            error = $"Could not derive a valid action id from '{overrideId ?? doc.Slug}'.";
            return false;
        }

        var parameters = MapCrystalParameters(doc);
        var (extPlacements, extIcon, extAgentCallable, extTimeout) = ParseActionExtension(doc.Extensions);
        var placements = extPlacements is { Count: > 0 }
            ? extPlacements
            : [
                new CodingActionPlacement(CodingActionPlacementSurface.Slash, CodingActionCondition.Always, Order: 0),
                new CodingActionPlacement(CodingActionPlacementSurface.Sidebar, CodingActionCondition.Always, Order: 1),
            ];

        var timeout = extTimeout ?? Math.Clamp(doc.Steps.Sum(s => s.TimeoutSeconds), 30, 3600);
        var canonical = CrystalCodec.Serialize(doc, indented: true);

        definition = new CodingActionDefinition
        {
            Id = id,
            Name = doc.Name.Trim(),
            Description = doc.Description.Trim(),
            Scope = scope,
            Kind = CodingActionKind.Crystal,
            CrystalJson = canonical,
            Parameters = parameters,
            Placements = placements,
            AgentCallable = extAgentCallable ?? placements.Any(p => p.Surface == CodingActionPlacementSurface.Agent),
            TimeoutSeconds = Math.Clamp(timeout, 5, 3600),
            Icon = extIcon ?? "◆",
        };
        return true;
    }

    /// <summary>
    /// Promotes an active, verified learned procedure history from <see cref="IAgentProcedureStore"/>
    /// into a <see cref="CodingActionDefinition"/> (<see cref="CodingActionKind.Crystal"/>) pinned to Sidebar + Slash.
    /// </summary>
    public static CodingActionDefinition FromLearnedProcedure(
        AgentProcedureHistory history,
        CodingActionScope scope,
        string? overrideId = null)
    {
        ArgumentNullException.ThrowIfNull(history);
        if (history.ActiveRevisionId is not { } activeId)
            throw new InvalidOperationException($"Learned procedure '{history.Key.TaskId}' has no active verified revision.");

        var active = history.Revisions.SingleOrDefault(r => r.Id == activeId);
        if (active is not { State: AgentProcedureRevisionState.Active, Verification: not null }
            || string.IsNullOrWhiteSpace(active.CrystalDefinitionJson))
        {
            throw new InvalidOperationException($"Learned procedure '{history.Key.TaskId}' is not an active verified Crystal.");
        }

        return FromPortableCrystal(active.CrystalDefinitionJson, scope, overrideId);
    }

    /// <summary>
    /// Promotes an active, verified <see cref="CodingCrystalSummary"/> into a <see cref="CodingActionDefinition"/>
    /// (<see cref="CodingActionKind.Crystal"/>) ready to be saved and pinned in the Actions UI.
    /// </summary>
    public static CodingActionDefinition FromLearnedProcedure(
        CodingCrystalSummary summary,
        CodingActionScope scope,
        string? overrideId = null)
    {
        ArgumentNullException.ThrowIfNull(summary);
        if (summary.ActiveRevisionId is null || summary.IsUnverifiedImport || summary.HasUncertainOutcome)
            throw new InvalidOperationException($"Crystal '{summary.Slug}' must be locally verified and active before pinning as an Action.");

        var json = CrystalCodec.Serialize(summary.Document, indented: true);
        return FromPortableCrystal(json, scope, overrideId);
    }

    /// <summary>Maps portable <c>crystal/0.1</c> parameters to <see cref="CodingActionParameter"/> entries.</summary>
    public static IReadOnlyList<CodingActionParameter> MapCrystalParameters(CrystalDocument doc)
    {
        if (doc.Parameters is null || doc.Parameters.Count == 0)
            return [];

        var list = new List<CodingActionParameter>(doc.Parameters.Count);
        foreach (var (name, spec) in doc.Parameters)
        {
            string? defaultVal = null;
            if (spec.Default is not null)
            {
                defaultVal = CrystalJsonNodes.TryGetString(spec.Default, out var s)
                    ? s
                    : spec.Default.ToJsonString();
            }

            list.Add(new CodingActionParameter(
                Name: name,
                Description: spec.Description,
                Type: CrystalWireNames.ToWire(spec.Type),
                Required: spec.IsRequired,
                DefaultValue: defaultVal,
                Choices: spec.EnumValues));
        }

        return list;
    }

    private static bool TryCompileCommandsToCrystal(
        CodingActionDefinition def,
        bool indented,
        out CrystalDocument? document,
        out string? canonicalJson,
        out string? error)
    {
        document = null;
        canonicalJson = null;
        error = null;

        var steps = def.Steps ?? [];
        if (steps.Count == 0)
        {
            error = $"Commands action '{def.Name}' has no steps to export.";
            return false;
        }
        if (steps.Count > 32)
        {
            error = $"Commands action '{def.Name}' has {steps.Count} steps; crystal/0.1 allows at most 32 steps.";
            return false;
        }

        var slug = NormalizeCrystalSlug(def.Id);
        var name = SanitizeText(def.Name, 80, fallback: slug);
        var description = SanitizeText(
            string.IsNullOrWhiteSpace(def.Description) ? $"Exported from Talavine Code Action '{name}'." : def.Description,
            240,
            fallback: name);

        // Build parameter lookup (mapping original action parameter names to valid crystal identifier names).
        var crystalParams = new Dictionary<string, CrystalParamSpec>(StringComparer.Ordinal);
        var paramNameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var p in def.Parameters)
        {
            var identifier = NormalizeParamIdentifier(p.Name);
            if (identifier is null)
            {
                error = $"Parameter name '{p.Name}' cannot be mapped to a valid crystal/0.1 parameter identifier.";
                return false;
            }
            if (!TryMapActionParam(p, out var spec, out var paramErr))
            {
                error = paramErr;
                return false;
            }
            crystalParams[identifier] = spec!;
            paramNameMap[p.Name] = identifier;
        }

        var crystalSteps = new List<CrystalStep>(steps.Count);
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (string.IsNullOrWhiteSpace(step.Executable))
            {
                error = $"Step {i + 1} is missing an executable.";
                return false;
            }
            if (step.Background)
            {
                error = $"Step {i + 1} ('{step.Name ?? step.Executable}') runs in the background; background daemons cannot be exported as portable crystal/0.1 steps.";
                return false;
            }
            if (step.Environment is { Count: > 0 })
            {
                error = $"Step {i + 1} sets custom environment variables, which are disallowed in portable crystal/0.1 shell.exec steps.";
                return false;
            }
            if (ContainsSecretPlaceholder(step.Executable)
                || ContainsSecretPlaceholder(step.WorkingDirectory)
                || (step.Arguments is not null && step.Arguments.Any(ContainsSecretPlaceholder)))
            {
                error = $"Step {i + 1} references a local vault {{{{secret:...}}}} placeholder. Portable crystal/0.1 files must remain Zero-Secret; use env_present preconditions instead.";
                return false;
            }
            if (ContainsPlaceholder(step.Executable))
            {
                error = $"Step {i + 1} uses a dynamic placeholder in its executable name, which is not permitted in portable crystal/0.1 steps.";
                return false;
            }

            var bindings = new List<CrystalBinding>();
            var argList = new JsonArray();
            var rawArgs = step.Arguments ?? [];

            for (var a = 0; a < rawArgs.Count; a++)
            {
                var rawArg = rawArgs[a] ?? string.Empty;
                if (!TryCompileArgument(rawArg, $"/argumentList/{a}", crystalParams, paramNameMap, out var literalNode, out var binding, out var argErr))
                {
                    error = $"Step {i + 1}, argument {a + 1}: {argErr}";
                    return false;
                }
                argList.Add(literalNode);
                if (binding is not null)
                    bindings.Add(binding);
            }

            var stepArgs = new JsonObject
            {
                ["fileName"] = step.Executable.Trim(),
                ["argumentList"] = argList,
            };

            if (!string.IsNullOrWhiteSpace(step.WorkingDirectory))
            {
                if (ContainsPlaceholder(step.WorkingDirectory))
                {
                    if (!TryCompileArgument(step.WorkingDirectory, "/workingDirectory", crystalParams, paramNameMap, out var wdNode, out var wdBinding, out var wdErr))
                    {
                        error = $"Step {i + 1} workingDirectory: {wdErr}";
                        return false;
                    }
                    stepArgs["workingDirectory"] = wdNode;
                    if (wdBinding is not null)
                        bindings.Add(wdBinding);
                }
                else
                {
                    var normalizedWd = step.WorkingDirectory.Trim().Replace('\\', '/');
                    while (normalizedWd.StartsWith("./", StringComparison.Ordinal))
                        normalizedWd = normalizedWd[2..];
                    if (normalizedWd != ".")
                    {
                        if (!CrystalCodec.IsValidPosixWorkspaceRelativePath(normalizedWd, 260, out var wdPathErr))
                        {
                            error = $"Step {i + 1} workingDirectory '{step.WorkingDirectory}' is not a portable workspace-relative path: {wdPathErr}";
                            return false;
                        }
                        stepArgs["workingDirectory"] = normalizedWd;
                    }
                }
            }

            var stepId = NormalizeStepId(step.Name, i + 1);
            // Ensure unique step IDs across steps.
            if (crystalSteps.Any(s => string.Equals(s.Id, stepId, StringComparison.Ordinal)))
                stepId = $"step-{i + 1}";

            // Validate against CodingCrystalHost safety rules before exporting so we never emit an unrunnable Crystal.
            var previewArgs = new List<string>(rawArgs.Count);
            foreach (var rawA in rawArgs)
                previewArgs.Add(CommandPlaceholderRegex().Replace(rawA ?? string.Empty, "placeholder"));
            var safetyErr = CodingCrystalHost.ValidateStructuredShellInvocation(step.Executable.Trim(), previewArgs);
            if (safetyErr is not null)
            {
                error = $"Step {i + 1} ('{step.Name ?? step.Executable}') cannot be exported as a portable crystal/0.1 step: {safetyErr}";
                return false;
            }

            var stepTimeout = Math.Clamp(step.TimeoutSeconds ?? def.TimeoutSeconds, 5, 600);
            crystalSteps.Add(new CrystalStep
            {
                Id = stepId,
                ToolId = "shell.exec",
                SideEffect = CrystalSideEffect.Exec,
                Arguments = stepArgs,
                Bindings = bindings.Count > 0 ? bindings : null,
                TimeoutSeconds = stepTimeout,
                Expectations = step.ContinueOnError ? null : new CrystalExpectations { ExitCode = 0 },
            });
        }

        var doc = new CrystalDocument
        {
            SpecVersion = CrystalDocument.CurrentSpecVersion,
            Slug = slug,
            Name = name,
            Description = description,
            Mode = CrystalMode.VerifiedCompletion,
            Commands = [$"/{def.Id}"],
            Parameters = crystalParams.Count > 0 ? crystalParams : null,
            Preconditions = [new CrystalPrecondition { Kind = CrystalPreconditionKind.ToolAvailable, ToolId = "shell.exec" }],
            Steps = crystalSteps,
            Safety = new CrystalSafetyPolicy
            {
                AllowedSideEffects = [CrystalSideEffect.Exec],
                RequireConfirmation = false,
            },
            Extensions = MergeActionExtension(null, def),
        };

        var validation = CrystalCodec.Validate(doc);
        if (!validation.IsValid)
        {
            error = $"Compiled crystal/0.1 failed validation ({validation.FirstFailureCode}): {string.Join("; ", validation.Errors)}";
            return false;
        }

        document = doc;
        canonicalJson = CrystalCodec.Serialize(doc, indented);
        return true;
    }

    private static bool TryCompileArgument(
        string rawArg,
        string targetPointer,
        Dictionary<string, CrystalParamSpec> crystalParams,
        Dictionary<string, string> paramNameMap,
        out JsonNode? literalNode,
        out CrystalBinding? binding,
        out string? error)
    {
        literalNode = null;
        binding = null;
        error = null;

        var matches = CommandPlaceholderRegex().Matches(rawArg);
        if (matches.Count == 0)
        {
            literalNode = JsonValue.Create(rawArg);
            return true;
        }

        // Reject host-bound placeholders that cannot port across repositories/machines.
        foreach (Match m in matches)
        {
            var token = m.Groups["token"].Value;
            if (HostBoundPlaceholders.Contains(token))
            {
                error = $"Host-bound placeholder '{{{token}}}' cannot be exported as a portable crystal/0.1 binding.";
                return false;
            }
        }

        // Exact single placeholder covering the whole argument -> Direct binding for string/path/enum.
        if (matches.Count == 1 && matches[0].Index == 0 && matches[0].Length == rawArg.Length)
        {
            var paramId = EnsureParameter(matches[0].Groups["token"].Value, crystalParams, paramNameMap, out var spec, out error);
            if (paramId is null) return false;

            if (spec!.Type is CrystalParamType.String or CrystalParamType.Path or CrystalParamType.Enum)
            {
                literalNode = null;
                binding = CrystalBinding.DirectInput(targetPointer, "/" + paramId);
                return true;
            }
        }

        // Build a single-pass crystal/0.1 template binding.
        var sb = new StringBuilder(rawArg.Length + 16);
        var slots = new Dictionary<string, CrystalValueRef>(StringComparer.Ordinal);
        var cursor = 0;

        foreach (Match m in matches)
        {
            if (m.Index > cursor)
                sb.Append(EscapeCrystalTemplateBraces(rawArg[cursor..m.Index]));

            var paramId = EnsureParameter(m.Groups["token"].Value, crystalParams, paramNameMap, out var spec, out error);
            if (paramId is null) return false;

            sb.Append("{{");
            sb.Append(paramId);
            sb.Append("}}");

            slots[paramId] = new CrystalValueRef
            {
                Source = CrystalValueSource.Input,
                SourcePointer = "/" + paramId,
                SafetyClass = spec!.Type switch
                {
                    CrystalParamType.Path => CrystalSlotSafetyClass.Path,
                    CrystalParamType.Integer => CrystalSlotSafetyClass.Integer,
                    CrystalParamType.Boolean => CrystalSlotSafetyClass.Boolean,
                    _ => CrystalSlotSafetyClass.StrictToken,
                },
            };

            cursor = m.Index + m.Length;
        }

        if (cursor < rawArg.Length)
            sb.Append(EscapeCrystalTemplateBraces(rawArg[cursor..]));

        literalNode = null;
        binding = CrystalBinding.CreateTemplate(targetPointer, sb.ToString(), slots);
        return true;
    }

    private static string? EnsureParameter(
        string token,
        Dictionary<string, CrystalParamSpec> crystalParams,
        Dictionary<string, string> paramNameMap,
        out CrystalParamSpec? spec,
        out string? error)
    {
        spec = null;
        error = null;

        var rawName = token.StartsWith("arg:", StringComparison.OrdinalIgnoreCase) ? token[4..] : token;
        if (string.IsNullOrWhiteSpace(rawName))
        {
            error = $"Invalid placeholder '{{{token}}}'.";
            return null;
        }

        if (paramNameMap.TryGetValue(rawName, out var existingId) && crystalParams.TryGetValue(existingId, out var existingSpec))
        {
            spec = existingSpec;
            return existingId;
        }

        var normalized = NormalizeParamIdentifier(rawName);
        if (normalized is null)
        {
            error = $"Placeholder '{rawName}' cannot be mapped to a valid crystal/0.1 parameter name.";
            return null;
        }

        spec = new CrystalParamSpec
        {
            Type = CrystalParamType.String,
            Required = true,
            SafetyClass = CrystalStringSafetyClass.StrictToken,
        };
        crystalParams[normalized] = spec;
        paramNameMap[rawName] = normalized;
        return normalized;
    }

    private static bool TryMapActionParam(
        CodingActionParameter param,
        out CrystalParamSpec? spec,
        out string? error)
    {
        spec = null;
        error = null;

        var rawType = (param.Type ?? "string").Trim().ToLowerInvariant();
        var desc = string.IsNullOrWhiteSpace(param.Description) ? null : SanitizeText(param.Description, 200, fallback: "");
        if (string.IsNullOrEmpty(desc)) desc = null;

        if (param.Choices is { Count: > 0 })
        {
            if (param.DefaultValue is not null && !param.Choices.Contains(param.DefaultValue, StringComparer.Ordinal))
            {
                error = $"Parameter '{param.Name}' default value '{param.DefaultValue}' is not in its declared choices.";
                return false;
            }
            JsonNode? defNode = param.DefaultValue is not null ? JsonValue.Create(param.DefaultValue) : null;
            spec = new CrystalParamSpec
            {
                Type = CrystalParamType.Enum,
                Description = desc,
                Required = param.Required,
                Default = defNode,
                EnumValues = param.Choices,
            };
            return true;
        }

        switch (rawType)
        {
            case "path":
                spec = new CrystalParamSpec
                {
                    Type = CrystalParamType.Path,
                    Description = desc,
                    Required = param.Required,
                    Default = param.DefaultValue is not null ? JsonValue.Create(param.DefaultValue) : null,
                };
                return true;

            case "int" or "integer" or "number":
                JsonNode? intDef = null;
                if (!string.IsNullOrWhiteSpace(param.DefaultValue))
                {
                    if (!long.TryParse(param.DefaultValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var iv))
                    {
                        error = $"Integer parameter '{param.Name}' has non-integer default '{param.DefaultValue}'.";
                        return false;
                    }
                    intDef = JsonValue.Create(iv);
                }
                spec = new CrystalParamSpec
                {
                    Type = CrystalParamType.Integer,
                    Description = desc,
                    Required = param.Required,
                    Default = intDef,
                };
                return true;

            case "bool" or "boolean":
                JsonNode? boolDef = null;
                if (!string.IsNullOrWhiteSpace(param.DefaultValue))
                {
                    if (!bool.TryParse(param.DefaultValue, out var bv))
                    {
                        error = $"Boolean parameter '{param.Name}' has non-boolean default '{param.DefaultValue}'.";
                        return false;
                    }
                    boolDef = JsonValue.Create(bv);
                }
                spec = new CrystalParamSpec
                {
                    Type = CrystalParamType.Boolean,
                    Description = desc,
                    Required = param.Required,
                    Default = boolDef,
                };
                return true;

            default:
                spec = new CrystalParamSpec
                {
                    Type = CrystalParamType.String,
                    Description = desc,
                    Required = param.Required,
                    Default = param.DefaultValue is not null ? JsonValue.Create(param.DefaultValue) : null,
                    SafetyClass = CrystalStringSafetyClass.StrictToken,
                };
                return true;
        }
    }

    private static IReadOnlyDictionary<string, JsonNode?> MergeActionExtension(
        IReadOnlyDictionary<string, JsonNode?>? existingExtensions,
        CodingActionDefinition def)
    {
        var merged = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        if (existingExtensions is not null)
        {
            foreach (var kv in existingExtensions)
                merged[kv.Key] = kv.Value?.DeepClone();
        }

        var placementsArr = new JsonArray();
        foreach (var p in def.Placements)
        {
            placementsArr.Add(new JsonObject
            {
                ["surface"] = CodingActionParsing.FormatSurface(p.Surface),
                ["when"] = CodingActionParsing.FormatCondition(p.When),
                ["order"] = p.Order,
            });
        }

        var actionMeta = new JsonObject
        {
            ["scope"] = def.Scope.ToString().ToLowerInvariant(),
            ["placements"] = placementsArr,
            ["agentCallable"] = def.AgentCallable,
            ["timeoutSeconds"] = Math.Clamp(def.TimeoutSeconds, 5, 3600),
        };
        if (!string.IsNullOrWhiteSpace(def.Icon))
            actionMeta["icon"] = def.Icon;

        merged[ActionExtensionKey] = actionMeta;
        return merged;
    }

    private static (IReadOnlyList<CodingActionPlacement>? Placements, string? Icon, bool? AgentCallable, int? TimeoutSeconds)
        ParseActionExtension(IReadOnlyDictionary<string, JsonNode?>? extensions)
    {
        if (extensions is null || !extensions.TryGetValue(ActionExtensionKey, out var node) || node is not JsonObject meta)
            return (null, null, null, null);

        List<CodingActionPlacement>? placements = null;
        if (meta.TryGetPropertyValue("placements", out var pNode) && pNode is JsonArray pArr)
        {
            placements = [];
            var order = 0;
            foreach (var item in pArr)
            {
                if (item is not JsonObject po) continue;
                if (!po.TryGetPropertyValue("surface", out var sNode)
                    || !CrystalJsonNodes.TryGetString(sNode, out var surfaceStr)
                    || !CodingActionParsing.TryParseSurface(surfaceStr, out var surface))
                {
                    continue;
                }

                var cond = CodingActionCondition.Always;
                if (po.TryGetPropertyValue("when", out var wNode)
                    && CrystalJsonNodes.TryGetString(wNode, out var whenStr))
                {
                    CodingActionParsing.TryParseCondition(whenStr, out cond);
                }

                var ord = order++;
                if (po.TryGetPropertyValue("order", out var oNode) && CrystalJsonNodes.TryGetInt32(oNode, out var parsedOrd))
                    ord = parsedOrd;

                placements.Add(new CodingActionPlacement(surface, cond, ord));
            }
        }

        string? icon = null;
        if (meta.TryGetPropertyValue("icon", out var iNode) && CrystalJsonNodes.TryGetString(iNode, out var iconStr) && !string.IsNullOrWhiteSpace(iconStr))
            icon = iconStr;

        bool? agentCallable = null;
        if (meta.TryGetPropertyValue("agentCallable", out var acNode) && CrystalJsonNodes.TryGetBoolean(acNode, out var acVal))
            agentCallable = acVal;

        int? timeout = null;
        if (meta.TryGetPropertyValue("timeoutSeconds", out var tNode) && CrystalJsonNodes.TryGetInt32(tNode, out var tVal) && tVal is >= 5 and <= 3600)
            timeout = tVal;

        return (placements, icon, agentCallable, timeout);
    }

    private static bool ContainsLiteralSecret(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;

        // 1. Check raw text via CredentialPatterns (allows well-formed {{secret:name}} references while catching
        //    trailing literal secrets like "password={{secret:dummy}} Hunter2RealSecret").
        if (CredentialPatterns.Describe(value) is not null)
            return true;
        if (!string.Equals(CredentialPatterns.Scrub(value, "__SECRET__"), value, StringComparison.Ordinal))
            return true;

        // 2. Check after blanking secret references.
        var blanked = CredentialPatterns.BlankSecretReferences(value);
        if (!string.IsNullOrWhiteSpace(blanked))
        {
            if (CredentialPatterns.Describe(blanked) is not null)
                return true;
            if (!string.Equals(CredentialPatterns.Scrub(blanked, "__SECRET__"), blanked, StringComparison.Ordinal))
                return true;
        }

        // 3. Check after collapsing secret references to empty string (no spaces), catching split-token smuggling
        //    such as "sk-proj-{{secret:x}}ZZZZZZZZZZZZZZZZZZZZ".
        if (SecretPlaceholderRegex().IsMatch(value))
        {
            var collapsed = SecretPlaceholderRegex().Replace(value, string.Empty);
            if (!string.IsNullOrWhiteSpace(collapsed))
            {
                if (CredentialPatterns.Describe(collapsed) is not null)
                    return true;
                if (!string.Equals(CredentialPatterns.Scrub(collapsed, "__SECRET__"), collapsed, StringComparison.Ordinal))
                    return true;
            }
        }

        return false;
    }

    private static bool ContainsScriptHardcodedSecret(string script)
    {
        // Multi-line PEM private keys must be scanned across the full script.
        if (script.Contains("PRIVATE KEY-----", StringComparison.Ordinal))
        {
            var blankedAll = CredentialPatterns.BlankSecretReferences(script);
            if (CredentialPatterns.ContainsSourceCredentialLiteral(blankedAll))
                return true;
        }

        // Scan C# multi-line raw string literals ("""...""") as whole blocks so credentials cannot span lines.
        foreach (Match rawMatch in CSharpRawStringLiteralRegex().Matches(script))
        {
            var inner = rawMatch.Value;
            if (ContainsLiteralSecret(inner) || CredentialPatterns.ContainsSourceCredentialLiteral(inner))
                return true;
        }

        // Also check collapsed-around-secret-placeholder text so split vendor tokens cannot bypass detection.
        if (SecretPlaceholderRegex().IsMatch(script))
        {
            var collapsed = SecretPlaceholderRegex().Replace(script, string.Empty);
            if (CredentialPatterns.ContainsSourceCredentialLiteral(collapsed))
                return true;
        }

        // Scan line-by-line so a string literal ending with "secret: " on one line cannot pair
        // its closing quote with an unrelated opening quote on the following line.
        foreach (var line in script.Split('\n'))
        {
            if (CredentialPatterns.ContainsSourceCredentialLiteral(line))
                return true;
        }

        return false;
    }

    private static bool ContainsSecretPlaceholder(string? text)
        => !string.IsNullOrEmpty(text)
           && (SecretPlaceholderRegex().IsMatch(text) || AnySecretPlaceholderPrefixRegex().IsMatch(text));

    private static bool ContainsPlaceholder(string? text)
        => !string.IsNullOrEmpty(text) && CommandPlaceholderRegex().IsMatch(text);

    private static string EscapeCrystalTemplateBraces(string literal)
        => literal.Replace("{{", "{{{{", StringComparison.Ordinal).Replace("}}", "}}}}", StringComparison.Ordinal);

    private static string NormalizeCrystalSlug(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        var prevDash = false;
        foreach (var ch in raw.Trim().ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
            {
                sb.Append(ch);
                prevDash = false;
            }
            else if (sb.Length > 0 && !prevDash)
            {
                sb.Append('-');
                prevDash = true;
            }
        }
        var slug = sb.ToString().Trim('-');
        if (slug.Length > 48) slug = slug[..48].TrimEnd('-');
        if (slug.Length < 2) slug = slug.Length == 1 ? $"a-{slug}" : "action";
        return slug;
    }

    private static string NormalizeStepId(string? stepName, int oneBasedIndex)
    {
        if (string.IsNullOrWhiteSpace(stepName))
            return $"step-{oneBasedIndex}";
        var sb = new StringBuilder(stepName.Length);
        var prevSep = false;
        foreach (var ch in stepName.Trim().ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
            {
                sb.Append(ch);
                prevSep = false;
            }
            else if (sb.Length > 0 && !prevSep)
            {
                sb.Append(ch == '_' ? '_' : '-');
                prevSep = true;
            }
        }
        var id = sb.ToString().Trim('-', '_');
        if (id.Length > 48) id = id[..48].TrimEnd('-', '_');
        return id.Length > 0 ? id : $"step-{oneBasedIndex}";
    }

    private static string? NormalizeParamIdentifier(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '_')
                sb.Append(ch);
            else if (ch is '-' or '.' or ' ')
                sb.Append('_');
        }
        var id = sb.ToString();
        if (id.Length == 0) return null;
        if (char.IsDigit(id[0])) id = "_" + id;
        if (id.Length > 32) id = id[..32];
        return CrystalParamIdentifierRegex().IsMatch(id) ? id : null;
    }

    private static string SanitizeText(string? raw, int maxLength, string fallback)
    {
        var sb = new StringBuilder();
        foreach (var ch in (raw ?? string.Empty).Trim())
        {
            if (ch >= 0x20 && ch != 0x7F)
                sb.Append(ch);
            else if (ch is '\r' or '\n' or '\t')
                sb.Append(' ');
        }
        var cleaned = sb.ToString().Trim();
        if (cleaned.Length == 0) cleaned = fallback;
        return cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength].TrimEnd();
    }
}
