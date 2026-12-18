using System.Net;
using System.Text.Json;

namespace ClipJoin.Tests;

public sealed class SettingsTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ClipJoin-settings-");
    private string PathToSettings => Path.Combine(_folder.FullName, "settings.json");
    public void Dispose() => _folder.Delete(recursive: true);

    [Fact]
    public void OutputOptionsCanBeSavedWithoutAiAndCanBeChangedAgain()
    {
        var settings = AppSettings.Load(PathToSettings);
        Assert.True(settings.CompressCovers);
        Assert.True(settings.KeepSourceSizes);
        Assert.Equal(0, settings.MaxConcurrentGroups);
        Assert.Equal(ConflictResolution.Ask, settings.DefaultConflictResolution);
        Assert.False(settings.IsConfigured);

        settings.CompressCovers = false;
        settings.MaxConcurrentGroups = 1;
        settings.DefaultConflictResolution = ConflictResolution.Rename;
        settings.Save(PathToSettings);
        settings = AppSettings.Load(PathToSettings);
        Assert.False(settings.CompressCovers);
        Assert.Equal(1, settings.MaxConcurrentGroups);
        Assert.Equal(ConflictResolution.Rename, settings.DefaultConflictResolution);
        Assert.False(settings.IsConfigured);

        settings.CompressCovers = true;
        settings.Save(PathToSettings);
        Assert.True(AppSettings.Load(PathToSettings).CompressCovers);
        Assert.Single(_folder.GetFiles());
    }

    [Fact]
    public void ExistingSettingsKeepOtherChoicesAndDefaultToPreservingSourceSizes()
    {
        File.WriteAllText(PathToSettings,
            """{"CompressCovers":false,"MaxConcurrentGroups":2,"DefaultConflictResolution":"Skip"}""");
        var settings = AppSettings.Load(PathToSettings);
        Assert.True(settings.KeepSourceSizes);
        settings.KeepSourceSizes = false;
        settings.Save(PathToSettings);

        var reloaded = AppSettings.Load(PathToSettings);
        Assert.False(reloaded.KeepSourceSizes);
        Assert.False(reloaded.CompressCovers);
        Assert.Equal(2, reloaded.MaxConcurrentGroups);
        Assert.Equal(ConflictResolution.Skip, reloaded.DefaultConflictResolution);

        reloaded.KeepSourceSizes = true;
        reloaded.Save(PathToSettings);
        using var saved = JsonDocument.Parse(File.ReadAllText(PathToSettings));
        Assert.True(saved.RootElement.GetProperty("KeepSourceSizes").GetBoolean());
        Assert.False(saved.RootElement.GetProperty("CompressCovers").GetBoolean());
    }

    [Fact]
    public void InvalidPreferencesDoNotOptIntoOverwriteOrDisableCompression()
    {
        File.WriteAllText(PathToSettings,
            """{"DefaultConflictResolution":99,"Model":null,"ApiEndpoint":null,"CompressCovers":"unknown","MaxConcurrentGroups":999,"KeepSourceSizes":"false"}""");
        var settings = AppSettings.Load(PathToSettings);
        Assert.Equal(0, settings.MaxConcurrentGroups);
        Assert.Equal(ConflictResolution.Ask, settings.DefaultConflictResolution);
        Assert.Equal(AppSettings.DefaultModel, settings.Model);
        Assert.False(settings.IsConfigured);
        Assert.True(settings.CompressCovers);
        Assert.True(settings.KeepSourceSizes);
    }

    [Fact]
    public void CombinedEnumNamesDoNotGrantOverwrite()
    {
        File.WriteAllText(PathToSettings, """{"DefaultConflictResolution":"Ask,Overwrite"}""");
        Assert.Equal(ConflictResolution.Ask, AppSettings.Load(PathToSettings).DefaultConflictResolution);
    }

    [Fact]
    public void ExportShowsNewestErrorsFirstAndPreservesOriginalLogs()
    {
        var destination = Path.Combine(_folder.FullName, "report.txt");
        AiSortService.ExportLogs(_folder.FullName, destination);
        Assert.Contains("暂无错误日志", File.ReadAllText(destination));

        var prior = Path.Combine(_folder.FullName, "ai_error_20261015.log");
        File.WriteAllText(prior, "previous");
        File.WriteAllText(Path.Combine(_folder.FullName, "ai_error_20261016.log"), "latest");
        AiSortService.ExportLogs(_folder.FullName, destination);
        var report = File.ReadAllText(destination);
        Assert.Contains("latest", report);
        Assert.True(report.IndexOf("previous", StringComparison.Ordinal) > report.IndexOf("latest", StringComparison.Ordinal));
        Assert.Throws<IOException>(() => AiSortService.ExportLogs(_folder.FullName, prior));
        Assert.Equal("previous", File.ReadAllText(prior));
    }

    [Fact]
    public void CancelledExportKeepsPreviousReport()
    {
        var path = Path.Combine(_folder.FullName, "report.txt");
        File.WriteAllText(path, "old");
        Assert.Throws<OperationCanceledException>(() =>
            AiSortService.ExportLogs(_folder.FullName, path, new CancellationToken(true)));
        Assert.Equal("old", File.ReadAllText(path));
        Assert.Single(_folder.GetFiles());
    }

    [Fact]
    public void CorruptSettingsAreBackedUpWhenSavingDefaults()
    {
        File.WriteAllText(PathToSettings, "{");
        var settings = AppSettings.Load(PathToSettings);
        Assert.NotNull(settings.LoadWarning);
        settings.Save(PathToSettings);
        Assert.Null(AppSettings.Load(PathToSettings).LoadWarning);
        Assert.Equal("{", File.ReadAllText(Assert.Single(_folder.GetFiles("*.bak")).FullName));
    }

    [Fact]
    public void LegacySettingsKeepTheirValuesAndProtectTheKeyOnWindows()
    {
        const string legacy =
            """{"ApiEndpoint":"https://example.test/chat","ApiKey":"test-value","DefaultConflictResolution":"Skip"}""";
        File.WriteAllText(PathToSettings, legacy);
        var settings = AppSettings.Load(PathToSettings);
        Assert.True(settings.IsConfigured);
        Assert.True(settings.CompressCovers);
        Assert.Equal("test-value", settings.ApiKey);
        Assert.Equal(ConflictResolution.Skip, settings.DefaultConflictResolution);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Throws<PlatformNotSupportedException>(() => settings.Save(PathToSettings));
            Assert.Equal(legacy, File.ReadAllText(PathToSettings));
            return;
        }

        settings.Save(PathToSettings);
        var persisted = File.ReadAllText(PathToSettings);
        Assert.DoesNotContain("test-value", persisted);
        Assert.Contains("ProtectedApiKey", persisted);
        var reloaded = AppSettings.Load(PathToSettings);
        Assert.Equal(settings.ApiKey, reloaded.ApiKey);
        reloaded.ApiKey = "";
        reloaded.Save(PathToSettings);
        Assert.False(AppSettings.Load(PathToSettings).IsConfigured);
        Assert.DoesNotContain("ProtectedApiKey", File.ReadAllText(PathToSettings));
    }

    [Fact]
    public void UnreadableKeySurvivesSavingAnUnrelatedPreference()
    {
        File.WriteAllText(PathToSettings,
            """{"ApiEndpoint":"https://example.test/chat","ProtectedApiKey":"bad-data"}""");
        var settings = AppSettings.Load(PathToSettings);
        Assert.NotNull(settings.LoadWarning);
        Assert.False(settings.IsConfigured);
        settings.DefaultConflictResolution = ConflictResolution.Skip;
        settings.Save(PathToSettings);
        Assert.Equal(ConflictResolution.Skip, AppSettings.Load(PathToSettings).DefaultConflictResolution);
        Assert.Contains("bad-data", File.ReadAllText(PathToSettings));

        settings.ApiEndpoint = "https://other.test/chat";
        Assert.Throws<InvalidOperationException>(() => settings.Save(PathToSettings));
        Assert.Equal("https://example.test/chat", AppSettings.Load(PathToSettings).ApiEndpoint);
    }

    [Theory]
    [InlineData("", "test")]
    [InlineData("local/path", "test")]
    [InlineData("file:///tmp/chat", "test")]
    [InlineData("https://example.test/chat", "")]
    [InlineData("https://example.test/chat", "two words")]
    public void InvalidAiInputsAreRejectedBeforeNetworkUse(string endpoint, string apiKey)
    {
        var settings = new AppSettings { ApiEndpoint = endpoint, ApiKey = apiKey };
        Assert.False(settings.IsConfigured);
        Assert.NotNull(settings.GetAiValidationError());
    }
}

public sealed class AiSortServiceTests
{
    private static AppSettings TestSettings => new() { ApiEndpoint = "https://example.test/chat", ApiKey = "test-value" };

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => send(request, token);
    }

    [Fact]
    public async Task SortUsesOnlyNamesAndRestoresExactLocalPaths()
    {
        var first = Path.Combine("local-folder", "第1集.mp4");
        var second = Path.Combine("local-folder", "第2集.mp4");
        using var client = new HttpClient(new StubHandler(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(TestSettings.ApiEndpoint, request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var prompt = body.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
            Assert.DoesNotContain("local-folder", prompt);
            Assert.Contains("第2集.mp4", prompt);
            var content = "```json\n[\"第1集.MP4\",\"第2集.mp4\"]\n```";
            var result = new { choices = new[] { new { message = new { content } } } };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(result)) };
        }));
        var original = new List<string> { second, first };
        var sorted = await new AiSortService(client).SortFilesAsync(original, TestSettings);
        Assert.Equal([first, second], sorted);
        Assert.Equal([second, first], original);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[\"one\"]")]
    [InlineData("[\"one\",\"ONE\"]")]
    [InlineData("[\"one\",\"other\"]")]
    [InlineData("[\"one\",null]")]
    [InlineData("[\"one\",\"two\",\"three\"]")]
    [InlineData("[invalid]")]
    [InlineData("invalid")]
    public void SortRejectsPartialOrAmbiguousOrders(string response)
    {
        Assert.Throws<InvalidOperationException>(() => AiSortService.ParseSortResponse(response, ["one", "two"]));
    }

    [Theory]
    [InlineData("unexpected text")]
    [InlineData("{}")]
    [InlineData("{\"choices\":[]}")]
    [InlineData("{\"choices\":[{\"message\":{\"content\":\" \"}}]}")]
    public async Task ConnectionTestRejectsMalformedSuccessResponses(string body)
    {
        using var client = new HttpClient(new StubHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) })));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new AiSortService(client).TestConnectionAsync(TestSettings));
    }

    [Fact]
    public async Task ApiErrorDoesNotIncludeResponseBody()
    {
        using var client = new HttpClient(new StubHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("test-value") })));
        var error = await Assert.ThrowsAsync<HttpRequestException>(
            () => new AiSortService(client).TestConnectionAsync(TestSettings));
        Assert.Contains("400", error.Message);
        Assert.DoesNotContain("test-value", error.Message);
    }

    [Fact]
    public async Task SortPassesCancellationToHttpAndPropagatesItToCaller()
    {
        using var cts = new CancellationTokenSource();
        using var client = new HttpClient(new StubHandler((_, token) =>
        {
            cts.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(token);
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new AiSortService(client).SortFilesAsync(["one", "two"], TestSettings, cts.Token));
    }
}
