using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.LlmRouting.Configuration;
using SwarmCore.LlmRouting.Providers;
using SwarmCore.Coding.Comparison;
using SwarmCore.Coding.Crystals;
using Talavine.TestSupport;
using Xunit.Abstractions;

namespace SwarmCore.Coding.Tests;

public sealed class MarkdownCrystalLiveTests(ITestOutputHelper output)
{
    private const string ModelsVariable = "SWARMCODE_CRYSTAL_TEST_MODELS";

    private sealed class InstalledModelsFactAttribute : FactAttribute
    {
        public InstalledModelsFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ModelsVariable)))
                Skip = $"Set {ModelsVariable} to comma-separated codex-cli: and gemini-cli: models to use signed-in subscriptions.";
        }
    }

    [InstalledModelsFact]
    public async Task CompareMeasuredPromptTokensAndHeldOutAnswers()
    {
        var models = Environment.GetEnvironmentVariable(ModelsVariable)!
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToArray();
        Assert.NotEmpty(models);
        using var repo = TestTempDirectory.Create("crystal-live");
        using var work = TestTempDirectory.Create("crystal-cli");
        var options = Options.Create(new SubscriptionCliProviderOptions { WorkingDirectory = work.Path });
        var process = new DefaultSubscriptionCliProcessRunner(options: options);
        var policy = new DefaultMarkdownCrystalPolicyProvider(true);
        var runner = new MarkdownCrystalRunner(new InMemoryMarkdownCrystalStore(), policy);
        var benchmark = new MarkdownCrystalBenchmark(runner, policy);
        var ticket = $"WILLOW-{Random.Shared.Next(10000, 99999)}";
        var ramp = $"RAMP-{Random.Shared.Next(100, 999)}";
        var facts = $"# Dispatch\n\n- The active departure ticket is {ticket}. The retired ticket was FIR-33.\n\n" +
                    $"| Shipment | Pier | Ramp |\n| --- | --- | --- |\n| Amber | North | RAMP-19 |\n| Elm | South | {ramp} |\n";
        var archive = string.Join('\n', Enumerable.Range(1, 100).Select(i => $"- Inventory shelf {i} holds {2 * i} steel washers."));
        await File.WriteAllTextAsync(repo.Combine("handbook.md"), facts + "\n## Inventory\n\n" + archive);
        await File.WriteAllTextAsync(repo.Combine("ticket.md"), $"# Dispatch\n\n- Active ticket: {ticket}.");

        var cases = new[]
        {
            ("handbook.md", "What is the active departure ticket? Reply with only its code.", ticket),
            ("handbook.md", "Which ramp serves the Elm shipment? Reply with only the ramp code.", ramp),
            ("handbook.md", "What is the Narwhal permit? Reply with only its code, or exactly UNKNOWN if unspecified.", "UNKNOWN"),
            ("ticket.md", "What is the active ticket? Reply with only its code.", ticket)
        };
        var failures = new List<string>();
        foreach (var model in models)
        {
            ILlmProvider provider = model.Split(':')[0] switch
            {
                "codex-cli" => new CodexCliLlmProvider(options, process, NullLogger<CodexCliLlmProvider>.Instance),
                "gemini-cli" => new GeminiCliLlmProvider(options, process, NullLogger<GeminiCliLlmProvider>.Instance),
                _ => throw new ArgumentException("Choose a codex-cli: or gemini-cli: model.")
            };
            output.WriteLine(model);
            var crystalFirst = false;
            foreach (var (file, question, expected) in cases)
            {
                var pair = await benchmark.PrepareAsync(repo.Path, file, question, default);
                var input = new Dictionary<bool, int>();
                foreach (var crystal in new[] { crystalFirst, !crystalFirst })
                {
                    var result = await provider.GenerateResponseAsync(pair.Frame(question, crystal), model);
                    Assert.True(result.WasSuccessful, result.ErrorMessage);
                    Assert.True(result.UsageMeasurementComplete, $"{model} did not report complete token usage.");
                    input[crystal] = result.InputTokens;
                    Assert.True(input[crystal] > 0);
                    var answer = result.Content.Trim().Trim('*', '.', (char)96).Trim();
                    output.WriteLine($"{file} | {question} | {(crystal ? "crystal" : "raw")} | input {input[crystal]} | answer {answer} | expected {expected}");
                    if (!string.Equals(expected, answer, StringComparison.OrdinalIgnoreCase))
                        failures.Add($"{model} on {file} ({(crystal ? "crystal" : "raw")}) expected {expected}, got {answer}");
                }
                if (file == "handbook.md" && input[true] >= input[false])
                    failures.Add($"{model} on {file} did not save input tokens for {question}");
                crystalFirst = !crystalFirst;
            }
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }
}
