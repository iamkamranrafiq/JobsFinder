using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Cv;
using JobsFinder.Domain.Cv;
using JobsFinder.Infrastructure;
using JobsFinder.Infrastructure.Ai;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JobsFinder.IntegrationTests.Cv;

/// <summary>The Gemini adapter (JF-175), tested with a fake HTTP handler and a made-up key. No network or Docker.</summary>
public class GeminiAIProviderTests
{
    private const string FakeKey = "fake-gemini-key-for-tests";
    private const string CvText = "Ada Lovelace\nada@example.com\nSECRET-CV-SENTINEL";
    private const string BodySentinel = "RESPONSE-BODY-SENTINEL";

    private static readonly string ValidProfileJson =
        JsonSerializer.Serialize(CandidateProfileDataDto.Empty, CandidateProfileSchema.SerializerOptions);

    private static AIJsonRequest Request() =>
        new(UploadCvHandler.SystemPrompt, CvText, CandidateProfileSchema.Json, CandidateProfileSchema.Name);

    private static string Answer(params JsonObject[] parts) => new JsonObject
    {
        ["candidates"] = new JsonArray(new JsonObject
        {
            ["content"] = new JsonObject { ["role"] = "model", ["parts"] = new JsonArray(parts) },
            ["finishReason"] = "STOP",
        }),
    }.ToJsonString();

    [Fact]
    public async Task GeminiProvider_SendsJsonModeRequestWithSchemaModelAndKeyHeader_JF175_AC1()
    {
        var handler = new RecordingHandler(_ => Ok(Answer(new JsonObject { ["text"] = ValidProfileJson })));
        var sut = Create(handler);

        await sut.CompleteJsonAsync(Request(), CancellationToken.None);

        var sent = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal("https://gemini.test/v1beta/models/test-model:generateContent", sent.Uri.ToString());
        Assert.Empty(sent.Uri.Query);
        Assert.DoesNotContain(FakeKey, sent.Uri.ToString(), StringComparison.Ordinal);
        Assert.Equal(FakeKey, sent.Headers[GeminiAIProvider.ApiKeyHeader]);

        var body = JsonNode.Parse(sent.Body)!;
        Assert.Equal(UploadCvHandler.SystemPrompt, body["systemInstruction"]!["parts"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("user", body["contents"]![0]!["role"]!.GetValue<string>());
        Assert.Equal(CvText, body["contents"]![0]!["parts"]![0]!["text"]!.GetValue<string>());
        var config = body["generationConfig"]!;
        Assert.Equal("application/json", config["responseMimeType"]!.GetValue<string>());
        Assert.Equal(JsonNode.Parse(CandidateProfileSchema.Json)!.ToJsonString(), config["responseJsonSchema"]!.ToJsonString());
        Assert.Equal(1234, config["maxOutputTokens"]!.GetValue<int>());
        Assert.Equal(0, config["temperature"]!.GetValue<int>());
        // JF-179-AC3/AC5: no thinking setting is sent unless one is configured.
        Assert.Null(config["thinkingConfig"]);
    }

    [Fact]
    public void GeminiProvider_NoThinkingBudget_OmitsThinkingConfig_JF175_AC1()
    {
        var body = GeminiAIProvider.BuildBody(Request(), new GeminiOptions { ThinkingBudget = null });

        Assert.Null(body["generationConfig"]!["thinkingConfig"]);
    }

    [Fact]
    public async Task GeminiProvider_ValidResponse_ReturnsTextThatParsesAsProfile_JF175_AC1()
    {
        var sut = Create(new RecordingHandler(_ => Ok(Answer(new JsonObject { ["text"] = ValidProfileJson }))));

        var json = await sut.CompleteJsonAsync(Request(), CancellationToken.None);

        Assert.Equal(ValidProfileJson, json);
        var parsed = CandidateProfileSchema.Parse(json);
        Assert.True(parsed.IsValid, string.Join("; ", parsed.Errors));
    }

    [Fact]
    public async Task GeminiProvider_MultiplePartsAndThoughtPart_ConcatenatesNonThoughtText_JF175_AC1()
    {
        var half = ValidProfileJson.Length / 2;
        var sut = Create(new RecordingHandler(_ => Ok(Answer(
            new JsonObject { ["text"] = "thinking out loud", ["thought"] = true },
            new JsonObject { ["text"] = ValidProfileJson[..half] },
            new JsonObject { ["text"] = ValidProfileJson[half..] }))));

        var json = await sut.CompleteJsonAsync(Request(), CancellationToken.None);

        Assert.Equal(ValidProfileJson, json);
    }

    [Theory]
    [InlineData("""{"candidates":[]}""")]
    [InlineData("""{}""")]
    [InlineData("""{"promptFeedback":{"blockReason":"SAFETY"}}""")]
    [InlineData("""{"candidates":[{"content":{"parts":[{"text":"{}"}]},"finishReason":"SAFETY"}]}""")]
    [InlineData("""{"candidates":[{"content":{"parts":[{"text":"{\"identity\":"}]},"finishReason":"MAX_TOKENS"}]}""")]
    [InlineData("""{"candidates":[{"finishReason":"STOP"}]}""")]
    public async Task GeminiProvider_NoCandidatesOrBlocked_ReturnsEmptySoCallerRetries_JF175_AC1(string responseBody)
    {
        var sut = Create(new RecordingHandler(_ => Ok(responseBody)));

        var json = await sut.CompleteJsonAsync(Request(), CancellationToken.None);

        Assert.Equal(string.Empty, json);
        Assert.False(CandidateProfileSchema.Parse(json).IsValid);
    }

    [Fact]
    public async Task GeminiProvider_SchemaInvalidOutput_ReturnsRawTextForCallerValidation_JF175_AC3()
    {
        // D6: the adapter does not validate; UploadCvHandler retries and then reports cv_unreadable,
        // the same as for every provider.
        const string invalid = """{"unexpected":true}""";
        var sut = Create(new RecordingHandler(_ => Ok(Answer(new JsonObject { ["text"] = invalid }))));

        var json = await sut.CompleteJsonAsync(Request(), CancellationToken.None);

        Assert.Equal(invalid, json);
        Assert.False(CandidateProfileSchema.Parse(json).IsValid);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task GeminiProvider_NoApiKey_ThrowsProviderExceptionWithoutCallingHttp_JF175_AC2(string? key)
    {
        var handler = new RecordingHandler(_ => Ok(Answer(new JsonObject { ["text"] = ValidProfileJson })));
        var logger = new CapturingLogger();
        var sut = Create(handler, key, logger);

        await Assert.ThrowsAsync<AIProviderException>(() => sut.CompleteJsonAsync(Request(), CancellationToken.None));

        Assert.Empty(handler.Requests);
        Assert.Contains(logger.Messages, m => m.Contains("AI:Gemini:ApiKey is not set", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "BadRequest")]
    [InlineData(HttpStatusCode.Unauthorized, "Unauthorized")]
    [InlineData(HttpStatusCode.Forbidden, "Unauthorized")]
    [InlineData(HttpStatusCode.TooManyRequests, "RateLimited")]
    [InlineData(HttpStatusCode.InternalServerError, "ServerError")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "ServerError")]
    [InlineData(HttpStatusCode.NotFound, "Other")]
    public async Task GeminiProvider_ErrorStatus_ThrowsProviderExceptionAndLogsOnlyStatus_JF175_AC3(
        HttpStatusCode status, string errorType)
    {
        var errorBody = new JsonObject
        {
            ["error"] = new JsonObject
            {
                ["code"] = (int)status,
                ["message"] = $"{BodySentinel} {FakeKey}",
                ["status"] = "X",
            },
        }.ToJsonString();
        var logger = new CapturingLogger();
        var sut = Create(new RecordingHandler(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(errorBody, Encoding.UTF8, "application/json"),
        }), logger: logger);

        var e = await Assert.ThrowsAsync<AIProviderException>(() => sut.CompleteJsonAsync(Request(), CancellationToken.None));

        Assert.Equal($"Gemini API returned HTTP {(int)status} ({errorType})", Assert.Single(logger.Messages));
        AssertNoSecrets(logger, e);
    }

    [Fact]
    public async Task GeminiProvider_Timeout_ThrowsProviderExceptionAndLogsErrorType_JF175_AC3()
    {
        var logger = new CapturingLogger();
        var sut = Create(new RecordingHandler(_ => throw new TaskCanceledException("timed out")), logger: logger);

        var e = await Assert.ThrowsAsync<AIProviderException>(() => sut.CompleteJsonAsync(Request(), CancellationToken.None));

        Assert.Equal("Gemini API call failed (Timeout)", Assert.Single(logger.Messages));
        AssertNoSecrets(logger, e);
    }

    [Fact]
    public async Task GeminiProvider_TransportFailure_ThrowsProviderException_JF175_AC3()
    {
        var logger = new CapturingLogger();
        var sut = Create(new RecordingHandler(_ => throw new HttpRequestException("connection refused")), logger: logger);

        var e = await Assert.ThrowsAsync<AIProviderException>(() => sut.CompleteJsonAsync(Request(), CancellationToken.None));

        Assert.Equal("Gemini API call failed (Transport)", Assert.Single(logger.Messages));
        AssertNoSecrets(logger, e);
    }

    [Fact]
    public async Task GeminiProvider_NonJsonBody_ThrowsProviderException_JF175_AC3()
    {
        var logger = new CapturingLogger();
        var sut = Create(new RecordingHandler(_ => Ok($"<html>{BodySentinel}</html>")), logger: logger);

        var e = await Assert.ThrowsAsync<AIProviderException>(() => sut.CompleteJsonAsync(Request(), CancellationToken.None));

        Assert.Equal("Gemini API call failed (InvalidResponse)", Assert.Single(logger.Messages));
        AssertNoSecrets(logger, e);
    }

    [Fact]
    public async Task GeminiProvider_CallerCancels_PropagatesCancellation_JF175_AC3()
    {
        using var cts = new CancellationTokenSource();
        var sut = Create(new RecordingHandler(_ =>
        {
            cts.Cancel();
            throw new TaskCanceledException();
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.CompleteJsonAsync(Request(), cts.Token));
    }

    [Fact]
    public async Task UploadCv_GeminiWithoutKey_ReturnsAIUnavailable_JF175_AC2()
    {
        var sut = new UploadCvHandler(
            new NoCvRepository(),
            new NoUnitOfWork(),
            new UploadCvValidator(),
            new TextExtractor(),
            Create(new RecordingHandler(_ => Ok("{}")), apiKey: null),
            new CvParsingSettings(),
            TimeProvider.System);

        var result = await sut.HandleAsync(new UploadCvCommand("cv.pdf", [1, 2, 3]), CancellationToken.None);

        Assert.Equal(CvErrors.AIUnavailable, result.Error);
    }

    [Fact]
    public async Task UploadCv_GeminiQuotaExceeded_ReturnsAIUnavailable_JF175_AC3()
    {
        var sut = new UploadCvHandler(
            new NoCvRepository(),
            new NoUnitOfWork(),
            new UploadCvValidator(),
            new TextExtractor(),
            Create(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests))),
            new CvParsingSettings(),
            TimeProvider.System);

        var result = await sut.HandleAsync(new UploadCvCommand("cv.pdf", [1, 2, 3]), CancellationToken.None);

        Assert.Equal(CvErrors.AIUnavailable, result.Error);
    }

    [Fact]
    public void AddInfrastructure_ProviderGeminiWithoutKey_StartsAndRegistersGeminiNotFallback_JF175_AC2()
    {
        using var provider = BuildProvider(("AI:Provider", "Gemini"), ("AI:Anthropic:ApiKey", "fake-anthropic-key"));

        Assert.IsType<GeminiAIProvider>(provider.GetRequiredService<IAIProvider>());
    }

    [Fact]
    public void AddInfrastructure_ProviderGemini_ClientDoesNotFollowRedirects_JF175_AC3()
    {
        using var provider = BuildProvider(("AI:Provider", "Gemini"));
        HttpMessageHandler handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(nameof(IAIProvider));
        while (handler is DelegatingHandler { InnerHandler: { } inner })
        {
            handler = inner;
        }

        var sockets = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.False(sockets.AllowAutoRedirect);
        Assert.False(sockets.UseCookies);
    }

    [Theory]
    [InlineData("https://example.com/")]
    [InlineData("http://generativelanguage.googleapis.com/")]
    [InlineData("https://generativelanguage.googleapis.com.evil.test/")]
    public void AddInfrastructure_GeminiBaseUrlNotAllowedHost_Throws_JF175_AC3(string baseUrl)
    {
        var e = Assert.Throws<InvalidOperationException>(() =>
            BuildProvider(("AI:Provider", "Gemini"), ("AI:Gemini:BaseUrl", baseUrl), ("AI:Gemini:ApiKey", FakeKey)));

        Assert.DoesNotContain(FakeKey, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AIOptions_ProviderUnset_ResolvesAsBefore_JF175_AC4()
    {
        Assert.Equal(AIProviderKind.Stub, new AIOptions().ResolveProvider());
        Assert.Equal(
            AIProviderKind.Stub,
            new AIOptions { Gemini = new GeminiOptions { ApiKey = "k" } }.ResolveProvider());
        Assert.Equal(
            AIProviderKind.Anthropic,
            new AIOptions { Anthropic = new AnthropicOptions { ApiKey = "k" }, Gemini = new GeminiOptions { ApiKey = "k" } }.ResolveProvider());
        Assert.Equal(AIProviderKind.Gemini, new AIOptions { Provider = AIProviderKind.Gemini }.ResolveProvider());
    }

    [Fact]
    public void AddInfrastructure_ProviderUnset_KeepsStubOrAnthropic_JF175_AC4()
    {
        using (var stub = BuildProvider(("AI:Gemini:ApiKey", FakeKey)))
        {
            Assert.IsType<StubAIProvider>(stub.GetRequiredService<IAIProvider>());
        }

        using var anthropic = BuildProvider(("AI:Anthropic:ApiKey", "fake-anthropic-key"), ("AI:Gemini:ApiKey", FakeKey));
        Assert.IsType<AnthropicAIProvider>(anthropic.GetRequiredService<IAIProvider>());
    }

    [Fact]
    public void Appsettings_HasNoGeminiKey_JF175_AC2()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "JobsFinder.slnx")))
        {
            dir = dir.Parent;
        }

        foreach (var file in new[] { "appsettings.json", "appsettings.Development.json" })
        {
            var path = Path.Combine(dir!.FullName, "src", "JobsFinder.Api", file);
            if (!File.Exists(path))
            {
                continue;
            }

            using var settings = JsonDocument.Parse(File.ReadAllText(path));
            var hasKey = settings.RootElement.TryGetProperty("AI", out var ai)
                && ai.TryGetProperty("Gemini", out var gemini)
                && gemini.EnumerateObject().Any(p => p.Name.Contains("key", StringComparison.OrdinalIgnoreCase));
            Assert.False(hasKey, file);
        }
    }

    private static void AssertNoSecrets(CapturingLogger logger, Exception e)
    {
        foreach (var text in logger.Messages.Append(e.Message))
        {
            Assert.DoesNotContain(FakeKey, text, StringComparison.Ordinal);
            Assert.DoesNotContain("SECRET-CV-SENTINEL", text, StringComparison.Ordinal);
            Assert.DoesNotContain(BodySentinel, text, StringComparison.Ordinal);
        }
    }

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private static GeminiAIProvider Create(HttpMessageHandler handler, string? apiKey = FakeKey, ILogger<GeminiAIProvider>? logger = null)
    {
        var options = new AIOptions
        {
            Provider = AIProviderKind.Gemini,
            Gemini = new GeminiOptions { ApiKey = apiKey, Model = "test-model", MaxTokens = 1234 },
        };
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://gemini.test/") };
        return new GeminiAIProvider(http, options, logger ?? NullLogger<GeminiAIProvider>.Instance);
    }

    private static ServiceProvider BuildProvider(params (string Key, string Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings
                .Append((Key: "ConnectionStrings:JobsFinder", Value: "Host=unused"))
                .Select(s => KeyValuePair.Create(s.Key, (string?)s.Value)))
            .Build();

        return new ServiceCollection()
            .AddLogging()
            .AddSingleton(TimeProvider.System)
            .AddInfrastructure(configuration)
            .BuildServiceProvider();
    }

    private sealed record SentRequest(HttpMethod Method, Uri Uri, Dictionary<string, string> Headers, string Body);

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<SentRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new SentRequest(request.Method, request.RequestUri!, headers, body));
            return respond(request);
        }
    }

    private sealed class CapturingLogger : ILogger<GeminiAIProvider>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
            if (exception is not null)
            {
                Messages.Add(exception.ToString());
            }
        }
    }

    private sealed class TextExtractor : ICvTextExtractor
    {
        public Task<CvTextExtraction> ExtractAsync(byte[] content, CancellationToken cancellationToken) =>
            Task.FromResult(CvTextExtraction.Success(CvFormat.Pdf, CvText));
    }

    private sealed class NoCvRepository : ICvRepository
    {
        public Task<CvDto?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<CvDto?>(null);

        public Task<CvDto?> GetActiveAsync(CancellationToken cancellationToken) => Task.FromResult<CvDto?>(null);

        public Task<int?> GetLatestProfileVersionAsync(Guid cvDocumentId, CancellationToken cancellationToken) =>
            Task.FromResult<int?>(null);

        public Task<CvFileDto?> GetFileAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<CvFileDto?>(null);

        public void Add(CvDocument document) => throw new InvalidOperationException("Nothing may be stored.");

        public void Add(CandidateProfile profile) => throw new InvalidOperationException("Nothing may be stored.");
    }

    private sealed class NoUnitOfWork : IUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Nothing may be saved.");
    }
}
