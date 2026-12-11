using Microsoft.Extensions.Options;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;
using SwarmCore.Agent.ToolUseEngine;
using SwarmCore.Coding.Tools;
using SwarmCore.Missions;
using Xunit;

namespace SwarmCore.Coding.Tests;

public sealed class SpecialistModelToolTests : IDisposable
{
    private readonly string _root;
    private readonly string _outside;
    private readonly SandboxPathResolver _sandbox;

    public SpecialistModelToolTests()
    {
        var baseDir = SandboxPathResolver.ResolvePhysicalPath(Directory.CreateTempSubdirectory("specialist-tool-").FullName);
        _root = Path.Combine(baseDir, "repo");
        _outside = Path.Combine(baseDir, "outside");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
        _sandbox = new SandboxPathResolver(Options.Create(new SandboxOptions
        {
            Root = _root,
            AllowAbsolutePathsOutsideTurnWorkspace = false,
        }));
    }

    public void Dispose()
    {
        var parent = Directory.GetParent(_root)?.FullName;
        if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
            Directory.Delete(parent, recursive: true);
    }

    private sealed class StubResolver(params SpecialistModelDescriptor[] items) : ISpecialistModelResolver
    {
        public int Calls { get; private set; }
        public SpecialistModelQuery? LastQuery { get; private set; }

        public ValueTask<IReadOnlyList<SpecialistModelDescriptor>> GetAvailableAsync(
            SpecialistModelQuery? query,
            CancellationToken ct = default)
        {
            Calls++;
            LastQuery = query;
            if (query?.LocalInferenceOnly == true)
                return ValueTask.FromResult<IReadOnlyList<SpecialistModelDescriptor>>(
                    items.Where(i => i.IsLocal).ToArray());
            return ValueTask.FromResult<IReadOnlyList<SpecialistModelDescriptor>>(items);
        }
    }

    private sealed class FakeTurnContextAccessor(CurrentTurnContext? current) : ICurrentTurnContextAccessor
    {
        public CurrentTurnContext? Current { get; set; } = current;
    }

    private sealed class RecordingInvoker : ISpecialistModelInvoker
    {
        public int Calls { get; private set; }
        public SpecialistModelDescriptor? LastDescriptor { get; private set; }
        public SpecialistModelCall? LastCall { get; private set; }

        public Task<SpecialistModelResponse> InvokeAsync(
            SpecialistModelDescriptor descriptor,
            SpecialistModelCall call,
            CancellationToken ct = default)
        {
            Calls++;
            LastDescriptor = descriptor;
            LastCall = call;
            return Task.FromResult(new SpecialistModelResponse(
                Text: $"ok:{call.Capability}:{call.Prompt}",
                Provider: descriptor.Provider,
                Model: descriptor.Model));
        }
    }

    private static AgentTurnRequest TurnRequest() => new()
    {
        ConversationId = "conv-specialist",
        UserMessage = "inspect",
        CommunicationScope = AgentCommunicationScope.None,
    };

    private static AgentProfileSnapshot Profile() => new()
    {
        Id = Guid.NewGuid(),
        Name = "coder",
        SystemPrompt = "",
        EnabledToolIds = [],
    };

    private static ToolDescriptor DummyTool(string id) => ToolDescriptor.Create<string, string>(
        id, "coding", id, ToolCostClass.Cheap, ToolSideEffect.ReadOnly,
        (s, _) => Task.FromResult(s));

    [Fact]
    public async Task FilterHidesToolWhenNoSpecialistsAvailableAndKeepsWhenAvailable()
    {
        var tool = new SpecialistModelTool(_sandbox, new NoSpecialistModelResolver()).Descriptor;
        var tools = new IReadOnlyList<ToolDescriptor>[]
        {
            [DummyTool("code.read_file"), tool],
        }[0];

        var emptyFilter = new SpecialistModelToolFilter(new NoSpecialistModelResolver());
        var filtered = await emptyFilter.FilterAsync(TurnRequest(), Profile(), tools);
        Assert.DoesNotContain(filtered, t => t.ToolId == SpecialistModelTool.ToolId);
        Assert.Single(filtered);

        var populatedResolver = new StubResolver(new SpecialistModelDescriptor(
            SpecialistCapabilities.Vision, "OpenRouter", "vision-model", "vision (OpenRouter/vision-model)", false));
        var populatedFilter = new SpecialistModelToolFilter(populatedResolver);
        var kept = await populatedFilter.FilterAsync(TurnRequest(), Profile(), tools);
        Assert.Equal(2, kept.Count);
        Assert.Contains(kept, t => t.ToolId == SpecialistModelTool.ToolId);
    }

    [Fact]
    public async Task RejectsTraversalNonImageMissingAndOversizeWithoutCallingModel()
    {
        File.WriteAllBytes(Path.Combine(_outside, "secret.png"), [1, 2, 3, 4]);
        File.WriteAllText(Path.Combine(_root, "notes.txt"), "not an image");
        await using (var large = new FileStream(Path.Combine(_root, "huge.png"), FileMode.Create, FileAccess.Write))
        {
            large.SetLength(SpecialistModelTool.MaxImageBytes + 1);
        }

        var resolver = new StubResolver(new SpecialistModelDescriptor(
            SpecialistCapabilities.Vision, "OpenRouter", "vision-model", "vision", false));
        var invoker = new RecordingInvoker();
        var tool = new SpecialistModelTool(_sandbox, resolver, invoker);

        var traversal = await tool.ExecuteAsync(new()
        {
            Capability = SpecialistCapabilities.Vision,
            Prompt = "What is this?",
            ImagePath = "../outside/secret.png",
        }, CancellationToken.None);
        Assert.False(traversal.Ok);

        var nonImage = await tool.ExecuteAsync(new()
        {
            Capability = SpecialistCapabilities.Vision,
            Prompt = "What is this?",
            ImagePath = "notes.txt",
        }, CancellationToken.None);
        Assert.False(nonImage.Ok);

        var missing = await tool.ExecuteAsync(new()
        {
            Capability = SpecialistCapabilities.Vision,
            Prompt = "What is this?",
            ImagePath = "missing.png",
        }, CancellationToken.None);
        Assert.False(missing.Ok);

        var oversize = await tool.ExecuteAsync(new()
        {
            Capability = SpecialistCapabilities.Vision,
            Prompt = "What is this?",
            ImagePath = "huge.png",
        }, CancellationToken.None);
        Assert.False(oversize.Ok);

        Assert.Equal(0, invoker.Calls);
    }

    [Fact]
    public async Task VisionCallsInvokerWithImageBytesAndMediaType()
    {
        byte[] pngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        await File.WriteAllBytesAsync(Path.Combine(_root, "shot.png"), pngBytes);

        var descriptor = new SpecialistModelDescriptor(
            SpecialistCapabilities.Vision, "OpenRouter", "qwen-vl", "vision (OpenRouter/qwen-vl)", false);
        var invoker = new RecordingInvoker();
        var tool = new SpecialistModelTool(_sandbox, new StubResolver(descriptor), invoker);

        var result = await tool.ExecuteAsync(new()
        {
            Capability = "Vision",
            Prompt = "Describe the UI button.",
            ImagePath = "shot.png",
        }, CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal("ok:vision:Describe the UI button.", result.Text);
        Assert.Equal("OpenRouter", result.Provider);
        Assert.Equal("qwen-vl", result.Model);
        Assert.Equal(1, invoker.Calls);
        Assert.NotNull(invoker.LastCall);
        Assert.Equal("image/png", invoker.LastCall.ImageMediaType);
        Assert.Equal(pngBytes, invoker.LastCall.ImageBytes);
    }

    [Fact]
    public async Task FastExtractValidatesBoundsAndRejectsImagePath()
    {
        var descriptor = new SpecialistModelDescriptor(
            SpecialistCapabilities.FastExtract, "Ollama", "qwen3:8b", "local (Ollama/qwen3:8b)", true);
        var invoker = new RecordingInvoker();
        var tool = new SpecialistModelTool(_sandbox, new StubResolver(descriptor), invoker);

        var withImage = await tool.ExecuteAsync(new()
        {
            Capability = SpecialistCapabilities.FastExtract,
            Prompt = "Extract errors",
            ImagePath = "shot.png",
            TextInput = "error line",
        }, CancellationToken.None);
        Assert.False(withImage.Ok);

        var tooLong = await tool.ExecuteAsync(new()
        {
            Capability = SpecialistCapabilities.FastExtract,
            Prompt = "Extract errors",
            TextInput = new string('a', SpecialistModelTool.MaxTextInputChars + 1),
        }, CancellationToken.None);
        Assert.False(tooLong.Ok);
        Assert.Equal(0, invoker.Calls);

        var valid = await tool.ExecuteAsync(new()
        {
            Capability = SpecialistCapabilities.FastExtract,
            Prompt = "Extract error code",
            TextInput = "CS0246 missing using",
        }, CancellationToken.None);
        Assert.True(valid.Ok);
        Assert.Equal(1, invoker.Calls);
        Assert.Equal("CS0246 missing using", invoker.LastCall?.TextInput);
    }

    [Fact]
    public async Task UnavailableCapabilityReturnsStructuredFailure()
    {
        var onlyLocal = new SpecialistModelDescriptor(
            SpecialistCapabilities.FastExtract, "Ollama", "qwen3:8b", "local", true);
        var invoker = new RecordingInvoker();
        var tool = new SpecialistModelTool(_sandbox, new StubResolver(onlyLocal), invoker);

        var res = await tool.ExecuteAsync(new()
        {
            Capability = SpecialistCapabilities.Vision,
            Prompt = "Inspect screenshot",
            ImagePath = "shot.png",
        }, CancellationToken.None);

        Assert.False(res.Ok);
        Assert.Contains("vision", res.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, invoker.Calls);
    }

    [Fact]
    public async Task LocalInferenceOnlyTurnHidesCloudSpecialistsAndBlocksExecution()
    {
        var cloudVision = new SpecialistModelDescriptor(
            SpecialistCapabilities.Vision, "OpenRouter", "qwen-vl", "cloud-vision", IsLocal: false);
        var localExtract = new SpecialistModelDescriptor(
            SpecialistCapabilities.FastExtract, "Ollama", "qwen3:8b", "local-extract", IsLocal: true);

        var resolver = new StubResolver(cloudVision, localExtract);
        var toolDescriptor = new SpecialistModelTool(_sandbox, resolver).Descriptor;
        IReadOnlyList<ToolDescriptor> tools = [DummyTool("code.read_file"), toolDescriptor];

        var localOnlyRequest = TurnRequest() with
        {
            ProviderOverride = "Ollama",
            ModelOverride = "primary-local",
            LocalInferenceRoute = new SwarmCore.Abstractions.LlmRouting.LocalInferenceRoute(
                "Ollama", "primary-local", "http://127.0.0.1:11434", "sha256:abc"),
        };

        // Filter hides tool when only cloud specialist exists under LocalInferenceOnly.
        var cloudOnlyFilter = new SpecialistModelToolFilter(new StubResolver(cloudVision));
        var hidden = await cloudOnlyFilter.FilterAsync(localOnlyRequest, Profile(), tools);
        Assert.DoesNotContain(hidden, t => t.ToolId == SpecialistModelTool.ToolId);

        // Filter keeps tool when a local specialist is present.
        var mixedFilter = new SpecialistModelToolFilter(resolver);
        var kept = await mixedFilter.FilterAsync(localOnlyRequest, Profile(), tools);
        Assert.Contains(kept, t => t.ToolId == SpecialistModelTool.ToolId);

        // At execution time, CurrentTurnContext propagates LocalInferenceOnly and blocks cloud vision.
        var invoker = new RecordingInvoker();
        var turnAccessor = new FakeTurnContextAccessor(new CurrentTurnContext(
            "conv-local", null, null, "Ollama", "primary-local") { LocalInferenceOnly = true });
        var runtimeTool = new SpecialistModelTool(_sandbox, resolver, invoker, turnAccessor);

        var blocked = await runtimeTool.ExecuteAsync(new()
        {
            Capability = SpecialistCapabilities.Vision,
            Prompt = "Inspect UI",
            ImagePath = "shot.png",
        }, CancellationToken.None);
        Assert.False(blocked.Ok);
        Assert.NotNull(resolver.LastQuery);
        Assert.True(resolver.LastQuery.LocalInferenceOnly);
        Assert.Equal(0, invoker.Calls);

        var allowed = await runtimeTool.ExecuteAsync(new()
        {
            Capability = SpecialistCapabilities.FastExtract,
            Prompt = "Extract code",
            TextInput = "error line",
        }, CancellationToken.None);
        Assert.True(allowed.Ok);
        Assert.Equal(1, invoker.Calls);
    }
}
