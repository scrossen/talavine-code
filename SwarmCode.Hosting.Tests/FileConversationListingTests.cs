using System.Text.Json;
using SwarmCore.Agent.Runtime;

namespace SwarmCode.Hosting.Tests;

public class FileConversationListingTests : TempDirTest
{
    private string HeaderPath => Path.Combine(Paths.SessionsDirectory, "listed.json");
    private string JournalPath => Path.Combine(Paths.SessionsDirectory, "listed.turns.jsonl");
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static string Info(string title = "Saved")
        => JsonSerializer.Serialize(new ChatConversationInfo("listed", title, null,
            new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2024, 1, 2, 0, 0, 0, DateTimeKind.Utc)), Web);

    [Theory]
    [InlineData("\"state\":[]")]
    [InlineData("\"state\":[],\"STATE\":{}")]
    [InlineData("\"turns\":{}")]
    [InlineData("\"turns\":[{\"id\":\"invalid-guid\"}]")]
    [InlineData("\"turns\":[{\"createdUtc\":\"invalid-date\"}],\"TURNS\":null")]
    [InlineData("\"info\":{\"profileId\":\"invalid-guid\"},\"INFO\":$info")]
    [InlineData("\"unknown\": [")]
    [InlineData("\"state\":{},\"unknown\":true,")]
    public async Task Listing_PreservesFullParserRejection_AndDoesNotWrite(string suffix)
    {
        var header = "{\"info\":" + Info() + "," + suffix.Replace("$info", Info()) + "}";
        File.WriteAllText(HeaderPath, header);
        var store = new FileConversationStore(Paths);

        Assert.Null(await store.GetAsync("listed"));
        Assert.Empty(await store.ListRecentAsync());
        Assert.Null(await store.GetLatestIdAsync());
        Assert.Equal(header, File.ReadAllText(HeaderPath));
        Assert.False(File.Exists(JournalPath));
    }

    [Theory]
    [InlineData("\"state\":{}")]
    [InlineData("\"STATE\":{},\"TURNS\":null")]
    [InlineData("\"state\":null")]
    [InlineData("\"state\":{\"array\":[null,{},false,42]},\"turns\":[]")]
    [InlineData("\"unknown\":{\"nested\":[1,null]},\"turns\":null")]
    [InlineData("\"info\":$info,\"state\":{},\"STATE\":{\"kept\":true}")]
    public async Task Listing_PreservesModernAndFallbackHeaders(string suffix)
    {
        var header = "{\"info\":" + Info("First") + "," + suffix.Replace("$info", Info("Last")) + "}";
        File.WriteAllText(HeaderPath, header);
        var store = new FileConversationStore(Paths);
        var expected = await store.GetAsync("listed");

        Assert.Equal(expected, Assert.Single(await store.ListRecentAsync()));
        Assert.Equal("listed", await store.GetLatestIdAsync());
        Assert.Equal(header, File.ReadAllText(HeaderPath));
        Assert.False(File.Exists(JournalPath));
    }

    [Fact]
    public async Task Listing_UsesWebInfoRules_AndRetainsUnknownFields()
    {
        const string header = """
            {"INFO":{"ID":"listed","Title":"Old","TITLE":"Last","ProfileId":null,
              "CreatedUtc":"2024-01-01T00:00:00Z","LASTACTIVITYUTC":"2024-01-02T00:00:00Z",
              "IsPinned":true,"unknown":[1,2]},"STATE":{},"TURNS":null,
              "unknown":{"state":[]}}
            """;
        File.WriteAllText(HeaderPath, header);
        var store = new FileConversationStore(Paths);

        var listed = Assert.Single(await store.ListRecentAsync());
        Assert.Equal("Last", listed.Title);
        Assert.True(listed.IsPinned);
        Assert.Equal(await store.GetAsync("listed"), listed);
        Assert.Equal(header, File.ReadAllText(HeaderPath));
    }

    [Fact]
    public async Task RepeatedListing_SeesAnotherStoresHeaderEdits()
    {
        var writer = new FileConversationStore(Paths);
        await writer.GetOrCreateAsync("listed", "Before");
        var reader = new FileConversationStore(Paths);
        Assert.Equal("Before", Assert.Single(await reader.ListRecentAsync()).Title);

        await writer.RenameAsync("listed", "After");
        await writer.SetPinnedAsync("listed", true);

        var listed = Assert.Single(await reader.ListRecentAsync());
        Assert.Equal("After", listed.Title);
        Assert.True(listed.IsPinned);
    }

    [Fact]
    public async Task ListingBeforeLegacyLoad_DoesNotMigrateOrCache()
    {
        var turnId = Guid.NewGuid();
        var header = "{\"info\":" + Info() + ",\"state\":{\"kept\":true},\"turns\":"
            + JsonSerializer.Serialize(new[] { new ChatTurnInfo(turnId, "listed", 0, "Question", null,
                null, null, DateTime.UtcNow, null) }, Web) + "}";
        File.WriteAllText(HeaderPath, header);
        var store = new FileConversationStore(Paths);

        Assert.Single(await store.ListRecentAsync());
        Assert.Equal(header, File.ReadAllText(HeaderPath));
        Assert.False(File.Exists(JournalPath));

        var edited = header.Replace("Saved", "Edited after listing");
        File.WriteAllText(HeaderPath, edited);
        Assert.Equal("Edited after listing", (await store.GetAsync("listed"))!.Title);
        Assert.Equal(turnId, Assert.Single(await store.LoadTurnsAsync("listed")).Id);
        Assert.True(File.Exists(JournalPath));
        Assert.DoesNotContain("\"turns\"", File.ReadAllText(HeaderPath));
        Assert.True(Assert.IsType<JsonElement>((await store.GetStateAsync("listed"))["kept"]).GetBoolean());
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("42")]
    [InlineData("\"text\"")]
    [InlineData("true")]
    [InlineData("{\"id\":42}")]
    [InlineData("{\"isPinned\":\"true\"}")]
    [InlineData("{\"profileId\":\"invalid-guid\"}")]
    public async Task Listing_RejectsInvalidInfoShapesLikeFullReads(string info)
    {
        var header = "{\"info\":" + info + ",\"state\":{}}";
        File.WriteAllText(HeaderPath, header);
        var store = new FileConversationStore(Paths);
        Assert.Null(await store.GetAsync("listed"));
        Assert.Empty(await store.ListRecentAsync());
        Assert.Equal(header, File.ReadAllText(HeaderPath));
    }

    [Theory]
    [InlineData("\"\\u0073tate\":[],\"STATE\":{}")]
    [InlineData("\"tu\\u0072ns\":[{\"id\":\"invalid-guid\"}],\"TURNS\":null")]
    [InlineData("\"\\u0069nfo\":{\"profileId\":\"invalid-guid\"},\"INFO\":$info")]
    public async Task Listing_RecognizesEscapedDuplicateNames(string suffix)
    {
        var header = "{\"info\":" + Info() + "," + suffix.Replace("$info", Info()) + "}";
        File.WriteAllText(HeaderPath, header);
        var store = new FileConversationStore(Paths);
        Assert.Null(await store.GetAsync("listed"));
        Assert.Empty(await store.ListRecentAsync());
        Assert.Equal(header, File.ReadAllText(HeaderPath));
    }

    [Theory]
    [InlineData(62, true)]
    [InlineData(63, true)]
    [InlineData(64, false)]
    [InlineData(65, false)]
    public async Task Listing_PreservesWholeDocumentDepthLimit(int arrayDepth, bool accepted)
    {
        var header = "{\"info\":" + Info() + ",\"state\":{},\"unknown\":"
            + new string('[', arrayDepth) + "null" + new string(']', arrayDepth) + "}";
        File.WriteAllText(HeaderPath, header);
        var store = new FileConversationStore(Paths);
        var expected = await store.GetAsync("listed");

        Assert.Equal(accepted, expected is not null);
        var listed = await store.ListRecentAsync();
        if (accepted) Assert.Equal(expected, Assert.Single(listed));
        else Assert.Empty(listed);
        Assert.Equal(header, File.ReadAllText(HeaderPath));
        Assert.False(File.Exists(JournalPath));
    }
}
