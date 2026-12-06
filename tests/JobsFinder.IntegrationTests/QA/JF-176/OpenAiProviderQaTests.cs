using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Cv;
using JobsFinder.Infrastructure;
using JobsFinder.Infrastructure.Ai;
using JobsFinder.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;

namespace JobsFinder.IntegrationTests.QA.JF176;

/// <summary>
/// Independent QA of JF-176 (OpenAI AI provider). The real Api and database run with AI:Provider=OpenAI; every
/// HttpClient's primary handler is a fake, so no request leaves the process and the real OpenAI API is never called.
/// CV content is made up.
/// </summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "QA")]
public sealed class OpenAiProviderQaTests(ApiFactory factory)
{
    private const string ClientName = "IAIProvider";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    // ---------- AC1 / BR2 ----------

    [Fact]
    [Trait("REQ", "JF-176-AC1")]
    public async Task TC01_ValidOpenAiAnswer_UploadReturns201WithSameProfile()
    {
        await using var host = Host.Start(factory, (_, _) => Ok(Envelope(ProfileJson())));
        var file = $"qa-jf176-{Guid.NewGuid():N}.docx";

        using var response = await host.UploadAsync(file);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var cv = await response.Content.ReadFromJsonAsync<CvDto>(Json);
        Assert.Equal("Zara Testperson", cv!.Profile.Data.Identity.FullName);
        Assert.Equal("zara.testperson@example.invalid", cv.Profile.Data.Contact.Email);
        Assert.Equal("Imaginary Widgets Co", cv.Profile.Data.CurrentEmployer);
        Assert.Equal(1, host.Fake.Calls);
        Assert.Equal(1, await host.StoredCountAsync(file));
    }

    [Fact]
    [Trait("REQ", "JF-176-AC1")]
    [Trait("REQ", "F1.4-BR2")]
    public async Task TC02_RequestShape_BearerHeaderOnly_StrictJsonSchema()
    {
        await using var host = Host.Start(factory, (_, _) => Ok(Envelope(ProfileJson())));

        using var response = await host.UploadAsync($"qa-jf176-{Guid.NewGuid():N}.docx");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var sent = Assert.Single(host.Fake.Requests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal("https://api.openai.com/v1/chat/completions", sent.Uri.GetLeftPart(UriPartial.Path));
        Assert.Equal(string.Empty, sent.Uri.Query);
        Assert.DoesNotContain(host.Key, sent.Uri.ToString(), StringComparison.Ordinal);
        Assert.Equal($"Bearer {host.Key}", sent.Headers["Authorization"]);

        var body = JsonNode.Parse(sent.Body)!;
        Assert.Equal("gpt-4.1-mini", body["model"]!.GetValue<string>());
        var messages = body["messages"]!.AsArray();
        Assert.Equal("system", messages[0]!["role"]!.GetValue<string>());
        Assert.Equal(UploadCvHandler.SystemPrompt, messages[0]!["content"]!.GetValue<string>());
        Assert.Equal("user", messages[1]!["role"]!.GetValue<string>());
        Assert.Contains(host.Marker, messages[1]!["content"]!.GetValue<string>(), StringComparison.Ordinal);
        var format = body["response_format"]!;
        Assert.Equal("json_schema", format["type"]!.GetValue<string>());
        Assert.True(format["json_schema"]!["strict"]!.GetValue<bool>());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(CandidateProfileSchema.Json), format["json_schema"]!["schema"]));
        Assert.Null(body["temperature"]);
        Assert.Null(body["reasoning_effort"]);
    }

    [Fact]
    [Trait("REQ", "JF-176-AC1")]
    public async Task TC03_ModelAndMaxTokens_ComeFromConfiguration()
    {
        await using var host = Host.Start(
            factory,
            (_, _) => Ok(Envelope(ProfileJson())),
            extra: new() { ["AI:OpenAI:Model"] = "gpt-qa-custom", ["AI:OpenAI:MaxTokens"] = "1234" });

        using var response = await host.UploadAsync($"qa-jf176-{Guid.NewGuid():N}.docx");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = JsonNode.Parse(Assert.Single(host.Fake.Requests).Body)!;
        Assert.Equal("gpt-qa-custom", body["model"]!.GetValue<string>());
        Assert.Equal(1234, body["max_completion_tokens"]!.GetValue<int>());
    }

    [Theory]
    [Trait("REQ", "JF-176-AC3")]
    [InlineData("{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":null,\"refusal\":\"I cannot help\"}}]}")]
    [InlineData("{\"choices\":[{\"finish_reason\":\"length\",\"message\":{\"role\":\"assistant\",\"content\":\"{\\\"identity\\\":\"}}]}")]
    [InlineData("{\"choices\":[{\"finish_reason\":\"content_filter\",\"message\":{\"role\":\"assistant\",\"content\":\"\"}}]}")]
    [InlineData("{\"choices\":[]}")]
    [InlineData("{}")]
    public async Task TC04_RefusedTruncatedOrEmptyAnswer_UploadFails_NotServerError(string envelope)
    {
        await using var host = Host.Start(factory, (_, _) => Ok(envelope));
        var file = $"qa-jf176-{Guid.NewGuid():N}.docx";

        using var response = await host.UploadAsync(file);

        await AssertProblemAsync(response, "cv_unreadable");
        Assert.Equal(0, await host.StoredCountAsync(file));
        host.AssertNoSecretsLogged();
    }

    [Fact]
    [Trait("REQ", "JF-176-AC1")]
    public async Task TC19_ReasoningEffort_SentOnlyWhenConfigured()
    {
        await using var host = Host.Start(
            factory,
            (_, _) => Ok(Envelope(ProfileJson())),
            extra: new() { ["AI:OpenAI:ReasoningEffort"] = "low" });

        using var response = await host.UploadAsync($"qa-jf176-{Guid.NewGuid():N}.docx");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = JsonNode.Parse(Assert.Single(host.Fake.Requests).Body)!;
        Assert.Equal("low", body["reasoning_effort"]!.GetValue<string>());
        Assert.Null(body["temperature"]);
    }

    // ---------- AC2 ----------

    [Fact]
    [Trait("REQ", "JF-176-AC2")]
    public async Task TC05_NoKey_ApiStarts_UploadUnavailable_NoFallback_NoCall()
    {
        await using var host = Host.Start(factory, (_, _) => Ok(Envelope(ProfileJson())), key: string.Empty);
        var file = $"qa-jf176-{Guid.NewGuid():N}.docx";

        using var health = await host.Client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        using var response = await host.UploadAsync(file);

        await AssertProblemAsync(response, "cv_ai_unavailable");
        Assert.Equal(0, host.Fake.Calls);
        Assert.Equal(0, await host.StoredCountAsync(file));
        Assert.Contains(host.Logs.Entries, e => e.Level == LogLevel.Warning && e.Category.Contains("OpenAI", StringComparison.Ordinal));
        host.AssertNoSecretsLogged();
    }

    [Fact]
    [Trait("REQ", "JF-176-AC2")]
    public async Task TC06_NoKey_ResolvedProviderIsOpenAiNotStubAnthropicOrGemini()
    {
        await using var host = Host.Start(factory, (_, _) => Ok(Envelope(ProfileJson())), key: string.Empty);

        await using var scope = host.Services.CreateAsyncScope();
        Assert.IsType<OpenAIAIProvider>(scope.ServiceProvider.GetRequiredService<IAIProvider>());

        using var sp = BuildInfrastructure(new()
        {
            ["AI:Provider"] = "OpenAI",
            ["AI:Anthropic:ApiKey"] = "qa-anthropic-fake",
            ["AI:Gemini:ApiKey"] = "qa-gemini-fake",
        });
        Assert.IsType<OpenAIAIProvider>(sp.GetRequiredService<IAIProvider>());
    }

    // ---------- AC3 ----------

    [Theory]
    [Trait("REQ", "JF-176-AC3")]
    [InlineData(429)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(500)]
    [InlineData(503)]
    public async Task TC07_ErrorStatus_UploadUnavailable_LogHasStatusOnly(int status)
    {
        await using var host = Host.Start(factory, (_, h) =>
            new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent($"{{\"error\":{{\"message\":\"echo {h.Marker}\",\"code\":\"x\"}}}}", Encoding.UTF8, "application/json"),
            });
        var file = $"qa-jf176-{Guid.NewGuid():N}.docx";

        using var response = await host.UploadAsync(file);

        var body = await AssertProblemAsync(response, "cv_ai_unavailable");
        Assert.DoesNotContain(host.Key, body, StringComparison.Ordinal);
        Assert.DoesNotContain(host.Marker, body, StringComparison.Ordinal);
        Assert.Equal(1, host.Fake.Calls);
        Assert.Equal(0, await host.StoredCountAsync(file));
        var warning = Assert.Single(host.Logs.Entries, e => e.Level == LogLevel.Warning && e.Category.EndsWith(nameof(OpenAIAIProvider), StringComparison.Ordinal));
        Assert.Contains(status.ToString(System.Globalization.CultureInfo.InvariantCulture), warning.Message, StringComparison.Ordinal);
        host.AssertNoSecretsLogged();
    }

    [Theory]
    [Trait("REQ", "JF-176-AC3")]
    [InlineData(429, "insufficient_quota", "QuotaExceeded")]
    [InlineData(429, "rate_limit_exceeded", "RateLimited")]
    [InlineData(401, "invalid_api_key", "Unauthorized")]
    public async Task TC08_KnownOpenAiErrorCodes_LogFixedLabel_NotRawMessage(int status, string code, string label)
    {
        await using var host = Host.Start(factory, (_, h) =>
            new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent(
                    $"{{\"error\":{{\"message\":\"Incorrect API key provided: {h.Marker}\",\"type\":\"t\",\"code\":\"{code}\"}}}}",
                    Encoding.UTF8,
                    "application/json"),
            });

        using var response = await host.UploadAsync($"qa-jf176-{Guid.NewGuid():N}.docx");

        await AssertProblemAsync(response, "cv_ai_unavailable");
        var warning = Assert.Single(host.Logs.Entries, e => e.Level == LogLevel.Warning && e.Category.EndsWith(nameof(OpenAIAIProvider), StringComparison.Ordinal));
        Assert.Contains(label, warning.Message, StringComparison.Ordinal);
        Assert.Contains(status.ToString(System.Globalization.CultureInfo.InvariantCulture), warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Incorrect API key", warning.Message, StringComparison.Ordinal);
        host.AssertNoSecretsLogged();
    }

    [Fact]
    [Trait("REQ", "JF-176-AC3")]
    public async Task TC09_Timeout_UploadUnavailable_NotServerError()
    {
        await using var host = Host.Start(
            factory,
            async (_, _, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                return Ok(Envelope(ProfileJson()));
            },
            extra: new() { ["AI:OpenAI:TimeoutSeconds"] = "1" });
        var file = $"qa-jf176-{Guid.NewGuid():N}.docx";

        using var response = await host.UploadAsync(file);

        await AssertProblemAsync(response, "cv_ai_unavailable");
        Assert.Equal(0, await host.StoredCountAsync(file));
        Assert.Contains(host.Logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Timeout", StringComparison.Ordinal));
        host.AssertNoSecretsLogged();
    }

    [Fact]
    [Trait("REQ", "JF-176-AC3")]
    [Trait("REQ", "F1.4-BR2")]
    public async Task TC10_SchemaInvalidOutputEveryTime_FailsAfterRetries_NothingStored()
    {
        await using var host = Host.Start(factory, (_, _) => Ok(Envelope("{\"identity\":\"not an object\",\"extra\":1}")));
        var file = $"qa-jf176-{Guid.NewGuid():N}.docx";

        using var response = await host.UploadAsync(file);

        await AssertProblemAsync(response, "cv_unreadable");
        Assert.Equal(3, host.Fake.Calls);
        Assert.Equal(0, await host.StoredCountAsync(file));
        host.AssertNoSecretsLogged();
    }

    [Fact]
    [Trait("REQ", "JF-176-AC3")]
    public async Task TC11_InvalidOnceThenValid_RetrySucceeds()
    {
        await using var host = Host.Start(factory, (_, h) =>
            Ok(Envelope(h.Calls == 1 ? "{\"oops\":true}" : ProfileJson())));

        using var response = await host.UploadAsync($"qa-jf176-{Guid.NewGuid():N}.docx");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(2, host.Fake.Calls);
    }

    [Fact]
    [Trait("REQ", "JF-176-AC3")]
    public async Task TC12a_NonJsonSuccessBody_UploadUnavailable()
    {
        await using var host = Host.Start(factory, (_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>gateway page</html>", Encoding.UTF8, "text/html") });
        var file = $"qa-jf176-{Guid.NewGuid():N}.docx";

        using var response = await host.UploadAsync(file);

        await AssertProblemAsync(response, "cv_ai_unavailable");
        Assert.Equal(0, await host.StoredCountAsync(file));
        host.AssertNoSecretsLogged();
    }

    [Fact]
    [Trait("REQ", "JF-176-AC3")]
    public async Task TC12b_TransportFailure_UploadUnavailable()
    {
        await using var host = Host.Start(factory, (_, _) => throw new HttpRequestException("connection refused (fake)"));
        var file = $"qa-jf176-{Guid.NewGuid():N}.docx";

        using var response = await host.UploadAsync(file);

        await AssertProblemAsync(response, "cv_ai_unavailable");
        Assert.Equal(0, await host.StoredCountAsync(file));
        host.AssertNoSecretsLogged();
    }

    [Fact]
    [Trait("REQ", "JF-176-AC3")]
    public async Task TC12c_HugeNonJsonErrorBody_UploadUnavailable_NoLeak()
    {
        await using var host = Host.Start(factory, (_, h) =>
            new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent(h.Marker + new string('x', 1_000_000), Encoding.UTF8, "text/plain"),
            });
        var file = $"qa-jf176-{Guid.NewGuid():N}.docx";

        using var response = await host.UploadAsync(file);

        await AssertProblemAsync(response, "cv_ai_unavailable");
        Assert.Equal(0, await host.StoredCountAsync(file));
        host.AssertNoSecretsLogged();
    }

    // ---------- AC4 / BR3 / egress (DI only: nothing is sent) ----------

    [Fact]
    [Trait("REQ", "JF-176-AC4")]
    public void TC13a_ProviderUnset_AnthropicKey_PicksAnthropic()
    {
        using var sp = BuildInfrastructure(new() { ["AI:Anthropic:ApiKey"] = "qa-anthropic-fake", ["AI:OpenAI:ApiKey"] = "qa-openai-fake" });
        Assert.IsType<AnthropicAIProvider>(sp.GetRequiredService<IAIProvider>());
    }

    [Fact]
    [Trait("REQ", "JF-176-AC4")]
    public void TC13b_ProviderUnset_NoAnthropicKey_PicksStubEvenWithOpenAiKey()
    {
        using var sp = BuildInfrastructure(new() { ["AI:OpenAI:ApiKey"] = "qa-openai-fake" });
        Assert.IsType<StubAIProvider>(sp.GetRequiredService<IAIProvider>());
    }

    [Theory]
    [Trait("REQ", "F1.4-BR3")]
    [InlineData("OpenAI")]
    [InlineData("openai")]
    public void TC14_ProviderSwapIsConfigurationOnly(string value)
    {
        using var sp = BuildInfrastructure(new() { ["AI:Provider"] = value, ["AI:OpenAI:ApiKey"] = "qa-openai-fake" });
        Assert.IsType<OpenAIAIProvider>(sp.GetRequiredService<IAIProvider>());
    }

    [Theory]
    [Trait("REQ", "JF-176-TechNote-Egress")]
    [InlineData("https://evil.example.com/")]
    [InlineData("http://api.openai.com/")]
    [InlineData("https://api.openai.com.evil.example/")]
    public void TC15_BaseUrlOffAllowedHost_StartupFails_WithoutKeyInMessage(string baseUrl)
    {
        const string key = "qa-openai-secret-should-not-leak";
        var ex = Assert.Throws<InvalidOperationException>(() => BuildInfrastructure(new()
        {
            ["AI:Provider"] = "OpenAI",
            ["AI:OpenAI:ApiKey"] = key,
            ["AI:OpenAI:BaseUrl"] = baseUrl,
        }));
        Assert.DoesNotContain(key, ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("REQ", "JF-176-TechNote-Egress")]
    public void TC16_OpenAiClient_DoesNotFollowRedirectsOrKeepCookies()
    {
        using var sp = BuildInfrastructure(new() { ["AI:Provider"] = "OpenAI", ["AI:OpenAI:ApiKey"] = "qa-openai-fake" });

        HttpMessageHandler? handler = sp.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(ClientName);
        while (handler is DelegatingHandler delegating)
        {
            handler = delegating.InnerHandler;
        }

        var sockets = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.False(sockets.AllowAutoRedirect);
        Assert.False(sockets.UseCookies);
    }

    // ---------- helpers ----------

    private static ServiceProvider BuildInfrastructure(Dictionary<string, string?> settings)
    {
        settings.TryAdd("ConnectionStrings:JobsFinder", "Host=qa.invalid;Database=none");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(configuration);
        return services.BuildServiceProvider();
    }

    private static string ProfileJson() => JsonSerializer.Serialize(
        CandidateProfileDataDto.Empty with
        {
            Identity = new ProfileIdentityDto("Zara Testperson", "Imaginary Platform Engineer"),
            Contact = new ProfileContactDto("zara.testperson@example.invalid", null, "Nowhere City"),
            CurrentEmployer = "Imaginary Widgets Co",
        },
        CandidateProfileSchema.SerializerOptions);

    private static string Envelope(string content) => new JsonObject
    {
        ["id"] = "chatcmpl-qa",
        ["choices"] = new JsonArray(new JsonObject
        {
            ["index"] = 0,
            ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = content, ["refusal"] = null },
            ["finish_reason"] = "stop",
        }),
    }.ToJsonString();

    private static HttpResponseMessage Ok(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static async Task<string> AssertProblemAsync(HttpResponseMessage response, string code)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"Expected 422 {code}, got {(int)response.StatusCode}: {text}");
        var problem = JsonDocument.Parse(text).RootElement;
        Assert.Equal(code, problem.GetProperty("code").GetString());
        return text;
    }

    internal sealed record SentRequest(HttpMethod Method, Uri Uri, Dictionary<string, string> Headers, string Body);

    internal sealed class FakeOpenAi(Func<HttpRequestMessage, FakeOpenAi, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        private int _calls;

        public ConcurrentQueue<SentRequest> Requests { get; } = new();

        public int Calls => Volatile.Read(ref _calls);

        public string Marker { get; set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Enqueue(new SentRequest(
                request.Method,
                request.RequestUri!,
                request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase),
                body));
            return await respond(request, this, cancellationToken);
        }
    }

    internal sealed record LogEntry(string Category, LogLevel Level, string Message);

    internal sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<LogEntry> Queue { get; } = new();

        public IReadOnlyList<LogEntry> Entries => [.. Queue];

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(CapturingLoggerProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var text = formatter(state, exception);
                if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
                {
                    text += " | " + string.Join(";", pairs.Select(p => $"{p.Key}={p.Value}"));
                }

                if (exception is not null)
                {
                    text += " | " + exception;
                }

                owner.Queue.Enqueue(new LogEntry(category, logLevel, text));
            }
        }
    }

    /// <summary>The Api with AI:Provider=OpenAI and every outbound HTTP call answered by <see cref="FakeOpenAi"/>.</summary>
    internal sealed class Host : IAsyncDisposable
    {
        private readonly WebApplicationFactory<Program> _app;

        private Host(WebApplicationFactory<Program> app, FakeOpenAi fake, CapturingLoggerProvider logs, string key, string marker)
        {
            _app = app;
            Fake = fake;
            Logs = logs;
            Key = key;
            Marker = marker;
            Client = app.CreateClient();
        }

        public FakeOpenAi Fake { get; }

        public CapturingLoggerProvider Logs { get; }

        public string Key { get; }

        public string Marker { get; }

        public HttpClient Client { get; }

        public IServiceProvider Services => _app.Services;

        public static Host Start(
            ApiFactory factory,
            Func<HttpRequestMessage, FakeOpenAi, HttpResponseMessage> respond,
            string? key = null,
            Dictionary<string, string?>? extra = null) =>
            Start(factory, (r, h, _) => Task.FromResult(respond(r, h)), key, extra);

        public static Host Start(
            ApiFactory factory,
            Func<HttpRequestMessage, FakeOpenAi, CancellationToken, Task<HttpResponseMessage>> respond,
            string? key = null,
            Dictionary<string, string?>? extra = null)
        {
            key ??= $"qa-fake-openai-key-{Guid.NewGuid():N}";
            var marker = $"QAMARKER{Guid.NewGuid():N}";
            var fake = new FakeOpenAi(respond) { Marker = marker };
            var logs = new CapturingLoggerProvider();

            var settings = new Dictionary<string, string?>
            {
                ["AI:Provider"] = "OpenAI",
                ["AI:OpenAI:ApiKey"] = key,
                ["AI:Anthropic:ApiKey"] = string.Empty,
                ["AI:Gemini:ApiKey"] = string.Empty,
            };
            foreach (var (k, v) in extra ?? [])
            {
                settings[k] = v;
            }

            var app = factory.WithWebHostBuilder(builder =>
            {
                foreach (var (k, v) in settings)
                {
                    builder.UseSetting(k, v);
                }

                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IAIProvider>();
                    var probe = new Dictionary<string, string?>(settings) { ["ConnectionStrings:JobsFinder"] = "Host=qa.invalid" };
                    var real = new ServiceCollection();
                    real.AddInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(probe).Build());
                    foreach (var descriptor in real.Where(d => d.ServiceType == typeof(IAIProvider)))
                    {
                        services.Add(descriptor);
                    }

                    services.ConfigureAll<HttpClientFactoryOptions>(o =>
                        o.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = fake));
                    services.AddSingleton<ILoggerProvider>(logs);
                });
            });

            var host = new Host(app, fake, logs, key, marker);
            host.AssertWiredToFake(settings);
            return host;
        }

        private void AssertWiredToFake(Dictionary<string, string?> settings)
        {
            var options = Services.GetRequiredService<AIOptions>();
            Assert.Equal(AIProviderKind.OpenAI, options.Provider);
            Assert.Equal(settings["AI:OpenAI:ApiKey"] ?? string.Empty, options.OpenAI.ApiKey ?? string.Empty);

            HttpMessageHandler? handler = Services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(ClientName);
            while (handler is DelegatingHandler delegating)
            {
                handler = delegating.InnerHandler;
            }

            Assert.Same(Fake, handler);
        }

        public Task<HttpResponseMessage> UploadAsync(string fileName)
        {
            var form = new MultipartFormDataContent();
            var file = new ByteArrayContent(MadeUpDocx(Marker));
            file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(file, "file", fileName);
            return Client.PostAsync("/api/cv", form);
        }

        public async Task<int> StoredCountAsync(string fileName)
        {
            await using var scope = Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.CvDocuments.CountAsync(d => d.FileName == fileName);
        }

        public void AssertNoSecretsLogged()
        {
            foreach (var entry in Logs.Entries)
            {
                if (Key.Length > 0)
                {
                    Assert.False(entry.Message.Contains(Key, StringComparison.Ordinal), $"Key leaked in log [{entry.Category}]: {entry.Message}");
                }

                Assert.False(entry.Message.Contains(Marker, StringComparison.Ordinal), $"CV text leaked in log [{entry.Category}]: {entry.Message}");
            }
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
        }

        private static byte[] MadeUpDocx(string marker)
        {
            string[] lines =
            [
                "Zara Testperson",
                "Imaginary Platform Engineer - Nowhere City",
                "zara.testperson@example.invalid",
                "Experience: Imaginary Widgets Co, Engineer, 2020 - present",
                $"Reference code {marker}",
            ];
            using var stream = new MemoryStream();
            using (var document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
            {
                var main = document.AddMainDocumentPart();
                main.Document = new Document(new Body(lines.Select(l => new Paragraph(new Run(new Text(l))))));
            }

            return stream.ToArray();
        }
    }
}
