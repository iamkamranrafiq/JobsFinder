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

/// <summary>The OpenAI adapter (JF-176), tested with a fake HTTP handler and a made-up key. No network or Docker.</summary>
public class OpenAIAIProviderTests
{
    private const string FakeKey = "sk-fake-openai-key-for-tests";
    private const string CvText = "Ada Lovelace\nada@example.com\nSECRET-CV-SENTINEL";
    private const string BodySentinel = "RESPONSE-BODY-SENTINEL";

    private static readonly string ValidProfileJson =
        JsonSerializer.Serialize(CandidateProfileDataDto.Empty, CandidateProfileSchema.SerializerOptions);

    private static AIJsonRequest Request() =>
        new(UploadCvHandler.SystemPrompt, CvText, CandidateProfileSchema.Json, CandidateProfileSchema.Name);

    private static string Answer(string? content, string finishReason = "stop", string? refusal = null) => new JsonObject
    {
        ["id"] = "chatcmpl-test",
        ["object"] = "chat.completion",
        ["choices"] = new JsonArray(new JsonObject
        {
            ["index"] = 0,
            ["message"] = new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = content,
                ["refusal"] = refusal,
            },
            ["finish_reason"] = finishReason,
        }),
    }.ToJsonString();

    [Fact]
    public async Task OpenAIProvider_SendsStrictJsonSchemaRequestWithModelAndBearerKey_JF176_AC1()
    {
        var handler = new RecordingHandler(_ => Ok(Answer(ValidProfileJson)));
        var sut = Create(handler);

        await sut.CompleteJsonAsync(Request(), CancellationToken.None);

        var sent = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal("https://openai.test/v1/chat/completions", sent.Uri.ToString());
        Assert.Empty(sent.Uri.Query);
        Assert.DoesNotContain(FakeKey, sent.Uri.ToString(), StringComparison.Ordinal);
        Assert.Equal($"Bearer {FakeKey}", sent.Headers["Authorization"]);

        var body = JsonNode.Parse(sent.Body)!;
        Assert.Equal("test-model", body["model"]!.GetValue<string>());
        Assert.Equal("system", body["messages"]![0]!["role"]!.GetValue<string>());
        Assert.Equal(UploadCvHandler.SystemPrompt, body["messages"]![0]!["content"]!.GetValue<string>());
        Assert.Equal("user", body["messages"]![1]!["role"]!.GetValue<string>());
        Assert.Equal(CvText, body["messages"]![1]!["content"]!.GetValue<string>());

        var format = body["response_format"]!;
        Assert.Equal("json_schema", format["type"]!.GetValue<string>());
        Assert.Equal(CandidateProfileSchema.Name, format["json_schema"]!["name"]!.GetValue<string>());
        Assert.True(format["json_schema"]!["strict"]!.GetValue<bool>());
        Assert.Equal(JsonNode.Parse(CandidateProfileSchema.Json)!.ToJsonString(), format["json_schema"]!["schema"]!.ToJsonString());
        Assert.Equal("object", format["json_schema"]!["schema"]!["type"]!.GetValue<string>());

        Assert.Equal(1234, body["max_completion_tokens"]!.GetValue<int>());
        Assert.False(body["store"]!.GetValue<bool>());
        Assert.Null(body["temperature"]);
        Assert.Null(body["max_tokens"]);
        Assert.Null(body["reasoning_effort"]);
    }

    [Theory]
    [InlineData("minimal", "minimal")]
    [InlineData("low", "low")]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    public void OpenAIProvider_ReasoningEffortSet_SendsIt_Unset_OmitsIt_JF176_AC1(string? configured, string? expected)
    {
        var body = OpenAIAIProvider.BuildBody(Request(), new OpenAIOptions { ReasoningEffort = configured });

        Assert.Equal(expected, body["reasoning_effort"]?.GetValue<string>());
    }

    [Fact]
    public async Task OpenAIProvider_ValidResponse_ReturnsContentThatParsesAsProfile_JF176_AC1()
    {
        var sut = Create(new RecordingHandler(_ => Ok(Answer(ValidProfileJson))));

        var json = await sut.CompleteJsonAsync(Request(), CancellationToken.None);

        Assert.Equal(ValidProfileJson, json);
        var parsed = CandidateProfileSchema.Parse(json);
        Assert.True(parsed.IsValid, string.Join("; ", parsed.Errors));
    }

    [Fact]
    public void CandidateProfileSchema_MeetsOpenAIStrictModeRules_JF176_AC1()
    {
        // OpenAI strict mode: every object lists all its properties as required and closes itself; no $ref.
        var schema = JsonNode.Parse(CandidateProfileSchema.Json)!;
        Assert.Equal("object", schema["type"]!.GetValue<string>());
        Assert.DoesNotContain("\"$ref\"", CandidateProfileSchema.Json, StringComparison.Ordinal);

        var objects = 0;
        Walk(schema, "$");
        Assert.True(objects > 5, $"Expected several object nodes, found {objects}.");

        void Walk(JsonNode? node, string path)
        {
            switch (node)
            {
                case JsonObject obj:
                    if (obj["properties"] is JsonObject properties)
                    {
                        objects++;
                        Assert.True(
                            obj["additionalProperties"] is JsonValue closed && !closed.GetValue<bool>(),
                            $"{path} must set additionalProperties: false.");
                        var required = (obj["required"] as JsonArray)?.Select(r => r!.GetValue<string>()).Order().ToArray() ?? [];
                        Assert.Equal(properties.Select(p => p.Key).Order().ToArray(), required);
                    }

                    foreach (var (key, child) in obj)
                    {
                        Walk(child, $"{path}.{key}");
                    }

                    break;
                case JsonArray array:
                    for (var i = 0; i < array.Count; i++)
                    {
                        Walk(array[i], $"{path}[{i}]");
                    }

                    break;
            }
        }
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"choices":[]}""")]
    [InlineData("""{"choices":[{"message":{"role":"assistant","content":null},"finish_reason":"stop"}]}""")]
    [InlineData("""{"choices":[{"message":{"role":"assistant","content":null,"refusal":"I can't help with that."},"finish_reason":"stop"}]}""")]
    [InlineData("""{"choices":[{"message":{"role":"assistant","content":"{\"identity\":"},"finish_reason":"length"}]}""")]
    [InlineData("""{"choices":[{"message":{"role":"assistant","content":"{}"},"finish_reason":"content_filter"}]}""")]
    [InlineData("""{"choices":[{"finish_reason":"stop"}]}""")]
    public async Task OpenAIProvider_NoChoicesRefusalTruncatedOrFiltered_ReturnsEmptySoCallerRetries_JF176_AC1(string responseBody)
    {
        var sut = Create(new RecordingHandler(_ => Ok(responseBody)));

        var json = await sut.CompleteJsonAsync(Request(), CancellationToken.None);

        Assert.Equal(string.Empty, json);
        Assert.False(CandidateProfileSchema.Parse(json).IsValid);
    }

    [Fact]
    public async Task OpenAIProvider_SchemaInvalidOutput_ReturnsRawContentForCallerValidation_JF176_AC3()
    {
        // D9: the adapter does not validate; UploadCvHandler retries and then reports cv_unreadable,
        // the same as for every provider.
        const string invalid = """{"unexpected":true}""";
        var sut = Create(new RecordingHandler(_ => Ok(Answer(invalid))));

        var json = await sut.CompleteJsonAsync(Request(), CancellationToken.None);

        Assert.Equal(invalid, json);
        Assert.False(CandidateProfileSchema.Parse(json).IsValid);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task OpenAIProvider_NoApiKey_ThrowsProviderExceptionWithoutCallingHttp_JF176_AC2(string? key)
    {
        var handler = new RecordingHandler(_ => Ok(Answer(ValidProfileJson)));
        var logger = new CapturingLogger();
        var sut = Create(handler, key, logger);

        await Assert.ThrowsAsync<AIProviderException>(() => sut.CompleteJsonAsync(Request(), CancellationToken.None));

        Assert.Empty(handler.Requests);
        Assert.Contains(logger.Messages, m => m.Contains("AI:OpenAI:ApiKey is not set", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "invalid_request_error", null, "BadRequest")]
    [InlineData(HttpStatusCode.Unauthorized, "invalid_request_error", "invalid_api_key", "Unauthorized")]
    [InlineData(HttpStatusCode.Forbidden, "invalid_request_error", null, "Unauthorized")]
    [InlineData(HttpStatusCode.NotFound, "invalid_request_error", "model_not_found", "Other")]
    [InlineData(HttpStatusCode.TooManyRequests, "insufficient_quota", "insufficient_quota", "QuotaExceeded")]
    [InlineData(HttpStatusCode.TooManyRequests, "requests", "rate_limit_exceeded", "RateLimited")]
    [InlineData(HttpStatusCode.TooManyRequests, "requests", "some_new_code", "RateLimited")]
    [InlineData(HttpStatusCode.InternalServerError, "server_error", null, "ServerError")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "server_error", null, "ServerError")]
    public async Task OpenAIProvider_ErrorStatus_ThrowsProviderExceptionAndLogsOnlyStatus_JF176_AC3(
        HttpStatusCode status, string type, string? code, string errorType)
    {
        var errorBody = new JsonObject
        {
            ["error"] = new JsonObject
            {
                ["message"] = $"{BodySentinel} Incorrect API key provided: {FakeKey}",
                ["type"] = type,
                ["param"] = null,
                ["code"] = code,
            },
        }.ToJsonString();
        var logger = new CapturingLogger();
        var sut = Create(new RecordingHandler(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(errorBody, Encoding.UTF8, "application/json"),
        }), logger: logger);

        var e = await Assert.ThrowsAsync<AIProviderException>(() => sut.CompleteJsonAsync(Request(), CancellationToken.None));

        Assert.Equal($"OpenAI API returned HTTP {(int)status} ({errorType})", Assert.Single(logger.Messages));
        Assert.Equal($"The AI provider returned HTTP {(int)status}.", e.Message);
        AssertNoSecrets(logger, e);
    }

    [Theory]
    [InlineData("<html>RESPONSE-BODY-SENTINEL</html>")]
    [InlineData("")]
    [InlineData("""{"error":"RESPONSE-BODY-SENTINEL"}""")]
    public async Task OpenAIProvider_ErrorStatusWithUnreadableBody_FallsBackToStatus_JF176_AC3(string errorBody)
    {
        var logger = new CapturingLogger();
        var sut = Create(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent(errorBody, Encoding.UTF8, "text/html"),
        }), logger: logger);

        var e = await Assert.ThrowsAsync<AIProviderException>(() => sut.CompleteJsonAsync(Request(), CancellationToken.None));

        Assert.Equal("OpenAI API returned HTTP 429 (RateLimited)", Assert.Single(logger.Messages));
        AssertNoSecrets(logger, e);
    }

    [Fact]
    public async Task OpenAIProvider_HugeErrorBody_ReadsOnlyTheCapAndFallsBackToStatus_JF176_AC3()
    {
        var huge = """{"error":{"code":"insufficient_quota","message":" """
            + new string('x', OpenAIAIProvider.MaxErrorBodyBytes * 2) + "\"}}";
        var logger = new CapturingLogger();
        var sut = Create(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent(huge, Encoding.UTF8, "application/json"),
        }), logger: logger);

        await Assert.ThrowsAsync<AIProviderException>(() => sut.CompleteJsonAsync(Request(), CancellationToken.None));

        Assert.Equal("OpenAI API returned HTTP 429 (RateLimited)", Assert.Single(logger.Messages));
    }

    [Fact]
    public async Task OpenAIProvider_Timeout_ThrowsProviderExceptionAndLogsErrorType_JF176_AC3()
    {
        var logger = new CapturingLogger();
        var sut = Create(new RecordingHandler(_ => throw new TaskCanceledException("timed out")), logger: logger);

        var e = await Assert.ThrowsAsync<AIProviderException>(() => sut.CompleteJsonAsync(Request(), CancellationToken.None));

        Assert.Equal("OpenAI API call failed (Timeout)", Assert.Single(logger.Messages));
        AssertNoSecrets(logger, e);
    }

    [Fact]
    public async Task OpenAIProvider_TransportFailure_ThrowsProviderException_JF176_AC3()
    {
        var logger = new CapturingLogger();
        var sut = Create(new RecordingHandler(_ => throw new HttpRequestException("connection refused")), logger: logger);

        var e = await Assert.ThrowsAsync<AIProviderException>(() => sut.CompleteJsonAsync(Request(), CancellationToken.None));

        Assert.Equal("OpenAI API call failed (Transport)", Assert.Single(logger.Messages));
        AssertNoSecrets(logger, e);
    }

    [Fact]
    public async Task OpenAIProvider_NonJsonBody_ThrowsProviderException_JF176_AC3()
    {
        var logger = new CapturingLogger();
        var sut = Create(new RecordingHandler(_ => Ok($"<html>{BodySentinel}</html>")), logger: logger);

        var e = await Assert.ThrowsAsync<AIProviderException>(() => sut.CompleteJsonAsync(Request(), CancellationToken.None));

        Assert.Equal("OpenAI API call failed (InvalidResponse)", Assert.Single(logger.Messages));
        AssertNoSecrets(logger, e);
    }

    [Fact]
    public async Task OpenAIProvider_CallerCancels_PropagatesCancellation_JF176_AC3()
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
    public async Task UploadCv_OpenAIWithoutKey_ReturnsAIUnavailable_JF176_AC2()
    {
        var result = await Upload(Create(new RecordingHandler(_ => Ok("{}")), apiKey: null));

        Assert.Equal(CvErrors.AIUnavailable, result.Error);
    }

    [Fact]
    public async Task UploadCv_OpenAIQuotaExceeded_ReturnsAIUnavailable_JF176_AC3()
    {
        var result = await Upload(Create(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent(
                """{"error":{"message":"You exceeded your current quota.","type":"insufficient_quota","param":null,"code":"insufficient_quota"}}""",
                Encoding.UTF8,
                "application/json"),
        })));

        Assert.Equal(CvErrors.AIUnavailable, result.Error);
    }

    [Fact]
    public void AddInfrastructure_ProviderOpenAIWithoutKey_StartsAndRegistersOpenAINotFallback_JF176_AC2()
    {
        using var provider = BuildProvider(
            ("AI:Provider", "OpenAI"),
            ("AI:Anthropic:ApiKey", "fake-anthropic-key"),
            ("AI:Gemini:ApiKey", "fake-gemini-key"));

        Assert.IsType<OpenAIAIProvider>(provider.GetRequiredService<IAIProvider>());
    }

    [Fact]
    public void AddInfrastructure_ProviderOpenAI_ClientDoesNotFollowRedirects_JF176_AC3()
    {
        using var provider = BuildProvider(("AI:Provider", "OpenAI"));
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
    [InlineData("http://api.openai.com/")]
    [InlineData("https://api.openai.com.evil.test/")]
    [InlineData("https://generativelanguage.googleapis.com/")]
    public void AddInfrastructure_OpenAIBaseUrlNotAllowedHost_Throws_JF176_AC3(string baseUrl)
    {
        var e = Assert.Throws<InvalidOperationException>(() =>
            BuildProvider(("AI:Provider", "OpenAI"), ("AI:OpenAI:BaseUrl", baseUrl), ("AI:OpenAI:ApiKey", FakeKey)));

        Assert.DoesNotContain(FakeKey, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OpenAIOptions_Defaults_PointAtOpenAIApiHost_JF176_AC1()
    {
        var options = new OpenAIOptions();

        Assert.Equal(new Uri("https://api.openai.com/"), options.BaseUrl);
        Assert.True(options.IsAllowedEndpoint());
        Assert.Null(options.ApiKey);
        Assert.Null(options.ReasoningEffort);
    }

    [Fact]
    public void AIOptions_ProviderUnset_ResolvesAsBefore_JF176_AC4()
    {
        Assert.Equal(AIProviderKind.Stub, new AIOptions().ResolveProvider());
        Assert.Equal(
            AIProviderKind.Stub,
            new AIOptions { OpenAI = new OpenAIOptions { ApiKey = "k" } }.ResolveProvider());
        Assert.Equal(
            AIProviderKind.Anthropic,
            new AIOptions { Anthropic = new AnthropicOptions { ApiKey = "k" }, OpenAI = new OpenAIOptions { ApiKey = "k" } }.ResolveProvider());
        Assert.Equal(AIProviderKind.OpenAI, new AIOptions { Provider = AIProviderKind.OpenAI }.ResolveProvider());
    }

    [Fact]
    public void AddInfrastructure_ProviderUnset_KeepsStubOrAnthropic_JF176_AC4()
    {
        using (var stub = BuildProvider(("AI:OpenAI:ApiKey", FakeKey)))
        {
            Assert.IsType<StubAIProvider>(stub.GetRequiredService<IAIProvider>());
        }

        using var anthropic = BuildProvider(("AI:Anthropic:ApiKey", "fake-anthropic-key"), ("AI:OpenAI:ApiKey", FakeKey));
        Assert.IsType<AnthropicAIProvider>(anthropic.GetRequiredService<IAIProvider>());
    }

    [Fact]
    public void Appsettings_HasNoOpenAIKey_JF176_AC2()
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
                && ai.TryGetProperty("OpenAI", out var openAI)
                && openAI.EnumerateObject().Any(p => p.Name.Contains("key", StringComparison.OrdinalIgnoreCase));
            Assert.False(hasKey, file);
        }
    }

    private static Task<JobsFinder.Application.Common.Result<CvDto>> Upload(IAIProvider ai) =>
        new UploadCvHandler(
            new NoCvRepository(),
            new NoUnitOfWork(),
            new UploadCvValidator(),
            new TextExtractor(),
            ai,
            new CvParsingSettings(),
            TimeProvider.System).HandleAsync(new UploadCvCommand("cv.pdf", [1, 2, 3]), CancellationToken.None);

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

    private static OpenAIAIProvider Create(HttpMessageHandler handler, string? apiKey = FakeKey, ILogger<OpenAIAIProvider>? logger = null)
    {
        var options = new AIOptions
        {
            Provider = AIProviderKind.OpenAI,
            OpenAI = new OpenAIOptions { ApiKey = apiKey, Model = "test-model", MaxTokens = 1234 },
        };
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://openai.test/") };
        return new OpenAIAIProvider(http, options, logger ?? NullLogger<OpenAIAIProvider>.Instance);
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

    private sealed class CapturingLogger : ILogger<OpenAIAIProvider>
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
