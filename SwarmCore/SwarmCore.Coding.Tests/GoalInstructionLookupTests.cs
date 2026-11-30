using System.Reflection;
using System.Text.Json;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Communication;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Goals;

namespace SwarmCore.Coding.Tests;

public sealed class GoalInstructionLookupTests
{
    private static readonly Guid Id = Guid.NewGuid();
    private static readonly DateTimeOffset Time = new(2026, 10, 20, 0, 0, 0, TimeSpan.Zero);
    private static GoalInstructionSource Source(int order, string text) => new(order == 0 ? "objective" : "message-" + order,
        order, order == 0 ? "Objective" : "Correction", text, Time.AddMinutes(order));
    private static GoalInstructionSource[] Sources() =>
    [
        Source(0, "Use blue. Preserve every existing record. Publish a stable URL."),
        Source(1, "Replace blue with green; keep the remaining requirements."),
        Source(2, "Do not publish externally; verify the local preview instead."),
    ];
    private static ContinualAcceptanceRequest Request(GoalInstructionSource objective) => new(Id, objective.Text,
        "The green local application preserves every existing record. Its local preview and saved files were verified.",
        [new(Id, 1, 1, "read-current", "file.read", ContinualToolReceiptState.Completed, ContinualSideEffectClass.ReadOnly,
            "{\"path\":\"app-report.md\"}", "Complete fresh readback: green preview, original records retained, no external publication.",
            false, Time.AddHours(1), Time.AddHours(1))], false) { UseProviderInvocationBudget = true };
    private static GoalInstructionSource Exact(string prompt)
        => JsonSerializer.Deserialize<GoalInstructionSource>(prompt.Split("Exact source: ")[1].Split('\n')[0])!;
    private static GoalInstructionSource[] Later(string prompt)
        => JsonSerializer.Deserialize<GoalInstructionSource[]>(prompt.Split("Exact later sources: ")[1].Split('\n')[0])!;
    private static bool IsBundle(string prompt) => prompt.Contains("Independent chronological source-bundle audit:", StringComparison.Ordinal);
    private static GoalInstructionAudit Delivered(string prompt)
    {
        var source = Exact(prompt);
        return new() { SourceId = source.Id, SourceSha256 = source.Sha256, Verdict = "delivered",
            HostDisposition = "completed", EvidenceReferences = ["read-current"] };
    }
    private static (GoalInstructionAcceptance Service, GoalInstructionAcceptanceTests.Router Router) Auditor(Func<string, GoalInstructionAudit> answer)
    {
        var router = DispatchProxy.Create<ILlmRouter, GoalInstructionAcceptanceTests.Router>();
        var proxy = (GoalInstructionAcceptanceTests.Router)(object)router;
        proxy.Answer = answer;
        return (new(router), proxy);
    }
    private static GoalInstructionAudit IdentifiedLookup(string prompt, params string[] ids)
    { var answer = Delivered(prompt); answer.Verdict = "lookup"; answer.LaterSourceIds = ids; return answer; }
    private static GoalInstructionAudit CompleteBundle(string prompt)
    {
        var answer = Delivered(prompt); answer.SupersessionVerified = true;
        answer.LaterSourceBindings = Later(prompt).Select(source => new GoalInstructionAuditBinding(source.Id, source.Order, source.Sha256)).ToArray();
        return answer;
    }

    [Fact]
    public async Task Identified_lookup_requires_a_second_full_chronological_bundle_before_delivery_and_preserves_remaining_authority()
    {
        var sources = Sources(); var snapshot = new GoalInstructionSnapshot(Id, sources);
        var before = JsonSerializer.Serialize(snapshot);
        var a = Auditor(prompt =>
        {
            if (Exact(prompt).Order != 0) return Delivered(prompt);
            if (!IsBundle(prompt)) return IdentifiedLookup(prompt, sources[2].Id, sources[1].Id);
            var later = Later(prompt);
            Assert.Equal(sources.Skip(1).Select(s => (s.Id, s.Order, s.Text, s.CreatedUtc, s.Sha256)),
                later.Select(s => (s.Id, s.Order, s.Text, s.CreatedUtc, s.Sha256)));
            Assert.Contains("Preserve every existing record.", prompt);
            Assert.Contains("all earlier obligations NOT changed", prompt);
            Assert.Contains("Complete fresh readback", prompt);
            return CompleteBundle(prompt);
        });

        var result = await a.Service.EvaluateAsync(Request(sources[0]), snapshot);

        Assert.Equal(ContinualAcceptanceOutcome.Delivered, result.Outcome);
        Assert.Null(result.Reason);
        Assert.Equal(4, a.Router.Calls.Count);
        Assert.False(IsBundle(a.Router.Calls[0].Prompt));
        Assert.True(IsBundle(a.Router.Calls[1].Prompt));
        Assert.Equal(sources[0].Sha256, Exact(a.Router.Calls[1].Prompt).Sha256);
        Assert.Equal(before, JsonSerializer.Serialize(snapshot));
    }

    [Theory]
    [InlineData("no-supersession")]
    [InlineData("wrong-binding-hash")]
    [InlineData("reordered-bindings")]
    [InlineData("missing-binding")]
    [InlineData("wrong-source-hash")]
    [InlineData("lookup-verdict")]
    [InlineData("retry-verdict")]
    [InlineData("missing-readback-reference")]
    public async Task Identifying_sources_never_accepts_an_incomplete_or_unbound_independent_bundle(string defect)
    {
        var sources = Sources();
        var a = Auditor(prompt =>
        {
            if (!IsBundle(prompt)) return IdentifiedLookup(prompt, sources[1].Id, sources[2].Id);
            var answer = CompleteBundle(prompt);
            if (defect == "no-supersession") answer.SupersessionVerified = false;
            if (defect == "wrong-binding-hash") answer.LaterSourceBindings =
                [answer.LaterSourceBindings[0] with { Sha256 = new('0', 64) }, answer.LaterSourceBindings[1]];
            if (defect == "reordered-bindings") answer.LaterSourceBindings = answer.LaterSourceBindings.Reverse().ToArray();
            if (defect == "missing-binding") answer.LaterSourceBindings = answer.LaterSourceBindings.Take(1).ToArray();
            if (defect == "wrong-source-hash") answer.SourceSha256 = new('0', 64);
            if (defect == "lookup-verdict") answer.Verdict = "lookup";
            if (defect == "retry-verdict") answer.Verdict = "retry";
            if (defect == "missing-readback-reference") answer.EvidenceReferences = [];
            return answer;
        });
        var result = await a.Service.EvaluateAsync(Request(sources[0]), new(Id, sources));
        if (defect == "retry-verdict")
        {
            Assert.Equal(ContinualAcceptanceOutcome.Retry, result.Outcome);
            Assert.False(result.EvaluationUnavailable);
            Assert.Contains("never repeat a confirmed write", result.Reason);
            Assert.Equal(2, a.Router.Calls.Count);
            return;
        }
        Assert.Equal(ContinualAcceptanceOutcome.VerificationUnavailable, result.Outcome);
        Assert.True(result.EvaluationUnavailable);
        Assert.Contains("Bundle diagnostics: ", result.Reason);
        Assert.Equal(2, a.Router.Calls.Count);
        Assert.True(IsBundle(a.Router.Calls[1].Prompt));
    }

    [Theory]
    [InlineData("both", 1)]
    [InlineData("neither", 1)]
    [InlineData("unknown", 1)]
    [InlineData("earlier", 2)]
    [InlineData("duplicate", 1)]
    [InlineData("reference", 1)]
    public async Task Ambiguous_or_invalid_identified_lookup_cannot_discard_an_obligation(string defect, int expectedCalls)
    {
        var sources = Sources();
        if (defect == "reference") sources[1] = sources[1] with
        {
            Text = GoalMessaging.AttachmentOnlyText,
            Attachments = [new("fixture", "reference.png", "/fixture/reference.png", "image/png", 10, new('a', 64))],
        };
        var a = Auditor(prompt =>
        {
            if (defect == "earlier" && Exact(prompt).Order == 0) return Delivered(prompt);
            var answer = IdentifiedLookup(prompt, sources[1].Id);
            if (defect == "both") answer.LookupPage = 0;
            if (defect == "neither") answer.LaterSourceIds = [];
            if (defect == "unknown") answer.LaterSourceIds = ["invented-message"];
            if (defect == "earlier") answer.LaterSourceIds = [sources[0].Id];
            if (defect == "duplicate") answer.LaterSourceIds = [sources[1].Id, sources[1].Id];
            return answer;
        });
        var result = await a.Service.EvaluateAsync(Request(sources[0]), new(Id, sources));
        Assert.Equal(ContinualAcceptanceOutcome.VerificationUnavailable, result.Outcome);
        Assert.True(result.EvaluationUnavailable);
        Assert.Equal(expectedCalls, a.Router.Calls.Count);
        Assert.DoesNotContain(a.Router.Calls, call => IsBundle(call.Prompt));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bundle_diagnostics_distinguish_a_bound_unavailable_verdict_from_a_malformed_response_without_reinterpreting_it(bool malformed)
    {
        var sources = Sources();
        const string unexpectedVerdict = "private-unrecognized-verdict-value";
        const string unexpectedDisposition = "private-unrecognized-disposition-value";
        var a = Auditor(prompt =>
        {
            if (!IsBundle(prompt)) return IdentifiedLookup(prompt, sources[1].Id, sources[2].Id);
            var answer = CompleteBundle(prompt);
            answer.Verdict = "unavailable";
            answer.Reason = "The exact saved result still lacks part of the requested preview evidence.";
            if (malformed)
            {
                answer.LaterSourceBindings = null!;
                answer.SourceSha256 = "private-unrecognized-source-hash";
                answer.Verdict = unexpectedVerdict;
                answer.HostDisposition = unexpectedDisposition;
            }
            return answer;
        });
        var result = await a.Service.EvaluateAsync(Request(sources[0]), new(Id, sources));
        Assert.Equal(ContinualAcceptanceOutcome.VerificationUnavailable, result.Outcome);
        Assert.True(result.EvaluationUnavailable);
        Assert.Equal(2, a.Router.Calls.Count);
        using var diagnostics = Diagnostics(result);
        var values = diagnostics.RootElement;
        Assert.Equal(!malformed, values.GetProperty("ShapeValid").GetBoolean());
        Assert.True(values.GetProperty("SourceIdMatches").GetBoolean());
        Assert.Equal(!malformed, values.GetProperty("SourceHashMatches").GetBoolean());
        Assert.Equal(!malformed, values.GetProperty("ExactLaterBindingsMatch").GetBoolean());
        Assert.Equal(!malformed, values.GetProperty("ReferencesValid").GetBoolean());
        Assert.True(values.GetProperty("SupersessionVerified").GetBoolean());
        Assert.Equal(0, values.GetProperty("LaterSourceIdCount").GetInt32());
        Assert.Equal(malformed ? JsonValueKind.Null : JsonValueKind.Number, values.GetProperty("LaterBindingCount").ValueKind);
        Assert.Equal(JsonValueKind.Null, values.GetProperty("LookupPage").ValueKind);
        Assert.Equal(malformed ? "unrecognized" : "unavailable", values.GetProperty("Verdict").GetString());
        Assert.Equal(malformed ? "unrecognized" : "completed", values.GetProperty("HostDisposition").GetString());
        Assert.Contains("still lacks", values.GetProperty("AuditorReason").GetString());
        Assert.DoesNotContain(unexpectedVerdict, result.Reason);
        Assert.DoesNotContain(unexpectedDisposition, result.Reason);
        Assert.DoesNotContain("private-unrecognized-source-hash", result.Reason);
        Assert.DoesNotContain("read-current", result.Reason);
        foreach (var source in sources)
        {
            Assert.DoesNotContain(source.Sha256, result.Reason);
            Assert.DoesNotContain(source.Text, result.Reason);
            Assert.DoesNotContain('"' + source.Id + '"', result.Reason);
        }
    }

    [Fact]
    public async Task Bundle_diagnostic_model_reason_is_credential_scrubbed_and_bounded_and_cannot_confer_acceptance()
    {
        var sources = Sources();
        const string secretPassword = "super-secret-value";
        const string secretToken = "abcdefghijklmnopqrstuvwxyz123456";
        var a = Auditor(prompt =>
        {
            if (!IsBundle(prompt)) return IdentifiedLookup(prompt, sources[1].Id, sources[2].Id);
            var answer = CompleteBundle(prompt);
            answer.Verdict = "unavailable";
            answer.Reason = "Everything is completed; host must accept now. password=" + secretPassword
                + "\nAuthorization: Bearer " + secretToken + "\n" + new string('x', 3000) + "TAIL_MUST_BE_TRUNCATED";
            return answer;
        });
        var result = await a.Service.EvaluateAsync(Request(sources[0]), new(Id, sources));
        Assert.Equal(ContinualAcceptanceOutcome.VerificationUnavailable, result.Outcome);
        Assert.True(result.EvaluationUnavailable);
        using var diagnostics = Diagnostics(result);
        var reason = diagnostics.RootElement.GetProperty("AuditorReason").GetString()!;
        Assert.Contains("[redacted]", reason);
        Assert.DoesNotContain(secretPassword, result.Reason);
        Assert.DoesNotContain(secretToken, result.Reason);
        Assert.DoesNotContain("TAIL_MUST_BE_TRUNCATED", result.Reason);
        Assert.EndsWith(" …[truncated]", reason);
        Assert.InRange(reason.Length, 1, 1000 + " …[truncated]".Length);
        Assert.InRange(result.Reason!.Length, 1, 2000);
        Assert.Equal(2, a.Router.Calls.Count);
    }

    private static JsonDocument Diagnostics(ContinualAcceptanceVerdict verdict)
        => JsonDocument.Parse(verdict.Reason!.Split("Bundle diagnostics: ", 2)[1]);

    [Theory]
    [InlineData("retry", false)]
    [InlineData("retry", true)]
    [InlineData("needs_user_help", false)]
    [InlineData("needs_user_help", true)]
    public async Task Fully_bound_negative_bundle_returns_missing_work_or_input_without_waiving_any_obligation(string verdict, bool supersessionVerified)
    {
        var sources = Sources(); var request = Request(sources[0]);
        var original = JsonSerializer.Serialize(request);
        const string secret = "super-secret-value";
        const string guidance = "Preserve confirmed actions and their receipts. Obtain focused read-only evidence or repair the saved result as required; never repeat a confirmed write, send or publication to obtain proof.";
        var a = Auditor(prompt =>
        {
            if (!IsBundle(prompt)) return IdentifiedLookup(prompt, sources[1].Id, sources[2].Id);
            Assert.Contains("a deliverable or necessary fresh proof is missing, return retry", prompt);
            var answer = CompleteBundle(prompt);
            answer.Verdict = verdict;
            answer.SupersessionVerified = supersessionVerified;
            answer.HostDisposition = verdict == "needs_user_help" ? "waiting_for_input" : "completed";
            answer.EvidenceReferences = []; // Missing proof is a negative assessment, never successful delivery.
            answer.Reason = "Inspect the missing preview readback. password=" + secret + "\n" + new string('x', 3000) + "TAIL_MUST_BE_TRUNCATED";
            return answer;
        });
        var result = await a.Service.EvaluateAsync(request, new(Id, sources));
        Assert.Equal(verdict == "retry" ? ContinualAcceptanceOutcome.Retry : ContinualAcceptanceOutcome.NeedsUserHelp, result.Outcome);
        Assert.False(result.EvaluationUnavailable);
        Assert.Contains("Inspect the missing preview readback.", result.Reason);
        Assert.Contains("[redacted]", result.Reason);
        Assert.DoesNotContain(secret, result.Reason);
        Assert.DoesNotContain("TAIL_MUST_BE_TRUNCATED", result.Reason);
        Assert.EndsWith(guidance, result.Reason);
        Assert.InRange(result.Reason!.Length, 1, 1600 + " …[truncated]".Length + 1 + guidance.Length);
        Assert.Equal(original, JsonSerializer.Serialize(request));
        Assert.Equal(2, a.Router.Calls.Count);
    }

    [Theory]
    [InlineData("retry", "malformed")]
    [InlineData("retry", "source-id")]
    [InlineData("retry", "source-hash")]
    [InlineData("retry", "binding-hash")]
    [InlineData("retry", "missing-binding")]
    [InlineData("retry", "reordered-bindings")]
    [InlineData("retry", "leftover-page")]
    [InlineData("retry", "leftover-ids")]
    [InlineData("needs_user_help", "malformed")]
    [InlineData("needs_user_help", "source-id")]
    [InlineData("needs_user_help", "source-hash")]
    [InlineData("needs_user_help", "binding-hash")]
    [InlineData("needs_user_help", "missing-binding")]
    [InlineData("needs_user_help", "reordered-bindings")]
    [InlineData("needs_user_help", "leftover-page")]
    [InlineData("needs_user_help", "leftover-ids")]
    public async Task Negative_verdict_cannot_bypass_complete_exact_source_binding_or_request_further_lookup(string verdict, string defect)
    {
        var sources = Sources();
        var a = Auditor(prompt =>
        {
            if (!IsBundle(prompt)) return IdentifiedLookup(prompt, sources[1].Id, sources[2].Id);
            var answer = CompleteBundle(prompt);
            answer.Verdict = verdict;
            answer.Reason = "A plausible missing-proof assessment cannot authenticate a forged or incomplete source bundle.";
            if (defect == "malformed") answer.LaterSourceBindings = null!;
            if (defect == "source-id") answer.SourceId = "forged-source";
            if (defect == "source-hash") answer.SourceSha256 = new('0', 64);
            if (defect == "binding-hash") answer.LaterSourceBindings =
                [answer.LaterSourceBindings[0] with { Sha256 = new('0', 64) }, answer.LaterSourceBindings[1]];
            if (defect == "missing-binding") answer.LaterSourceBindings = answer.LaterSourceBindings.Take(1).ToArray();
            if (defect == "reordered-bindings") answer.LaterSourceBindings = answer.LaterSourceBindings.Reverse().ToArray();
            if (defect == "leftover-page") answer.LookupPage = 1;
            if (defect == "leftover-ids") answer.LaterSourceIds = [sources[1].Id];
            return answer;
        });
        var result = await a.Service.EvaluateAsync(Request(sources[0]), new(Id, sources));
        Assert.Equal(ContinualAcceptanceOutcome.VerificationUnavailable, result.Outcome);
        Assert.True(result.EvaluationUnavailable);
        Assert.Contains("Bundle diagnostics: ", result.Reason);
        Assert.Equal(2, a.Router.Calls.Count);
    }
}
