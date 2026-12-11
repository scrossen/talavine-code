using System.Text;

namespace SwarmCore.Diagnostics.LogStorms;

/// <summary>
/// Turns a cluster of storms into one bounded goal for
/// the host's problem-solving agent. The goal carries the evidence
/// the agent would otherwise have to dig for (patterns, counts, raw samples,
/// the first stack trace) and names the tools it should use, so a small local
/// model can still make progress.
/// </summary>
public static class LogStormRepairGoal
{
    private const int MaxSampleLength = 600;
    private const int MaxExceptionLength = 3_000;

    public static string Build(IReadOnlyList<LogStormIncident> cluster, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(cluster);
        if (cluster.Count == 0)
        {
            throw new ArgumentException("A storm cluster needs at least one incident.", nameof(cluster));
        }

        var sb = new StringBuilder();
        sb.AppendLine(
            "You are the log-storm repair agent for this application. The application just logged the same warning/error " +
            "many times in a short window (an \"error storm\"). Find the ROOT CAUSE, fix it if the fix is low-risk, " +
            "verify the storm has stopped, and report. Keep the investigation bounded: do not wander beyond what " +
            "these storms need.");
        sb.AppendLine();
        sb.AppendLine($"STORMS DETECTED ({cluster.Count}) — most frequent first. Detected at {nowUtc:u}.");

        var ordered = cluster.OrderByDescending(incident => incident.Count).ToList();
        for (var index = 0; index < ordered.Count; index++)
        {
            var incident = ordered[index];
            sb.AppendLine();
            sb.AppendLine($"[{index + 1}] storm id={incident.Id} level={incident.Level} category={incident.Category}");
            sb.AppendLine($"    pattern: {incident.Pattern}");
            sb.AppendLine(
                $"    count={incident.Count} over {(incident.LastSeenUtc - incident.FirstSeenUtc).TotalSeconds:0}s " +
                $"(~{incident.EventsPerMinute(nowUtc):0} per minute), first seen {incident.FirstSeenUtc:HH:mm:ss}Z, last seen {incident.LastSeenUtc:HH:mm:ss}Z");
            foreach (var sample in incident.Samples.Take(2))
            {
                sb.AppendLine($"    sample: {Truncate(sample.ReplaceLineEndings(" "), MaxSampleLength)}");
            }
        }

        var exception = ordered
            .Select(incident => incident.ExceptionSample)
            .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));
        if (exception is not null)
        {
            sb.AppendLine();
            sb.AppendLine("FIRST EXCEPTION CAPTURED (truncated):");
            sb.AppendLine(Truncate(exception, MaxExceptionLength));
        }

        sb.AppendLine();
        sb.AppendLine("HOW TO WORK:");
        sb.AppendLine("  1. Identify the exact failing capability, provider, model, operation, and input shape from the evidence.");
        sb.AppendLine("     Read the patterns and exception. Storms in one cluster usually share ONE root cause");
        sb.AppendLine("     (for example: a routing preference points at a model that is not installed, a provider is");
        sb.AppendLine("     unreachable, a credential is dead, a background loop retries a permanently failing item).");
        sb.AppendLine("  2. Check the skill library first — a vetted playbook may already exist:");
        sb.AppendLine("       skills.search {query: \"<short description of the storm>\", category: \"Diagnostics\"}");
        sb.AppendLine("       skills.run {skillId: \"<id>\", arguments: {...}}");
        sb.AppendLine("     If a skill matches well (relevance >= 0.4) prefer it over hand-composing tools.");
        sb.AppendLine("  3. Otherwise use the diagnostic tools:");
        sb.AppendLine("       diagnostic.log-storms                      (current storm status — call this first and again at the end to verify)");
        sb.AppendLine("       diagnostic.recent-errors {provider, model}  (what the LLM router recorded as failures)");
        sb.AppendLine("       diagnostic.list-provider-settings          (which providers/models are configured and healthy)");
        sb.AppendLine("       diagnostic.search-llm-log {pattern}        (grep the LLM debug log for context)");
        sb.AppendLine("       diagnostic.ollama-status                   (installed local models, loaded models, runtime version)");
        sb.AppendLine("       diagnostic.search-ollama-log {pattern}     (native runner allocation/load errors and buffer sizes)");
        sb.AppendLine("       diagnostic.ollama-recover-embedding        (run, repair, and rerun the exact pinned embedding probe)");
        sb.AppendLine("       diagnostic.ping-provider {provider, model} (does a route actually answer right now)");
        sb.AppendLine("       model-scout.status / model-scout.explain-routing / model-scout.recommend");
        sb.AppendLine("  4. Fix, when the fix is low-risk and reversible:");
        sb.AppendLine("       diagnostic.apply-model-swap                (point a function at an installed, proven model)");
        sb.AppendLine("       diagnostic.ollama-pull-model {modelName}   (download a missing model when it is needed for local work)");
        sb.AppendLine("       model-scout.recover-route / model-scout.pin-route / model-scout.optimize-now");
        sb.AppendLine("       diagnostic.ollama-restart                  (only if the local runtime is wedged)");
        sb.AppendLine("       coding.run_fix_task                         (create and verify a code fix when diagnostics prove a software defect)");
        sb.AppendLine("       coding.repair_readiness                     (check repository and activation availability BEFORE coding)");
        sb.AppendLine("       coding.activate_fix {missionId}             (build and relaunch a verified coding mission when this host supports activation)");
        sb.AppendLine("       coding.activation_status {missionId}        (after relaunch, confirm Running, then repeat the ORIGINAL live probe)");
        sb.AppendLine("     NEVER: change or delete API keys, delete user data, disable a provider the user enabled,");
        sb.AppendLine("     or spend on a metered cloud provider that was not already in use.");
        sb.AppendLine("  5. Verify by repeating the SAME operation against the SAME provider/model and checking its concrete output.");
        sb.AppendLine("     Then call diagnostic.log-storms again and confirm the count no longer grows. A healthy chat route does not");
        sb.AppendLine("     prove embeddings work. A storm becoming inactive because retries stopped or exhausted is not proof of repair.");
        sb.AppendLine("     If code changed, inspect the coding task's diff and require its focused test plus the original failing probe.");
        sb.AppendLine("     coding.run_fix_task prepares an isolated patch; ApplicationState=NotApplied means the running binaries are unchanged.");
        sb.AppendLine("     A field install may have no source checkout. Do not invent a repository or claim a live function was replaced.");
        sb.AppendLine("     A built-in code fix needs an installed update/restart and a new live probe before it can close this incident.");
        sb.AppendLine("     RestartPending is resumable work, not success. Preserve the coding missionId across the relaunch; do not code the same patch again.");
        sb.AppendLine("     Do not report DONE unless the exact post-repair probe passes. If you cannot verify, report FAILED.");
        sb.AppendLine("  6. If a code fix cannot be applied here, prepare a report with support.prepare_repair_ticket.");
        sb.AppendLine("     Use the original storm id as incidentId and include diagnosis, synthetic repro, tests and patch/application status.");
        sb.AppendLine("     support.submit_repair_ticket sends to Talavine support when automatic support reports are enabled.");
        sb.AppendLine("     Do not include private messages, raw logs, credentials or source files. Reuse the same incidentId on later turns.");
        sb.AppendLine("     Report the returned receipt: Prepared/Blocked is not sent; DeliveryUnknown must not be retried with a new id.");
        sb.AppendLine("     A submitted support report is an escalation, not a repaired bug. Include its reference in FAILED.");
        sb.AppendLine();
        sb.AppendLine("FINISH with exactly one line:");
        sb.AppendLine("  DONE: <root cause in one sentence> — <what you changed, or 'no change needed'> — <how you verified>");
        sb.AppendLine("  or");
        sb.AppendLine("  FAILED: <what you found> — <why you could not fix it> — <the one thing the user should do>");

        return sb.ToString();
    }

    private static string Truncate(string text, int max)
        => text.Length <= max ? text : text[..max] + "…";
}
