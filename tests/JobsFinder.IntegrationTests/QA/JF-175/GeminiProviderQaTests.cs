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

namespace JobsFinder.IntegrationTests.QA.JF175;

/// <summary>
/// Independent QA of JF-175 (Gemini AI provider). The real Api and database run with AI:Provider=Gemini; every
/// HttpClient's primary handler is a fake, so no request ever leaves the process and the real Gemini API is never
/// called. CV content is made up. Judged from the ticket and the approved plan's decisions, not the developer's tests.
/// </summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "QA")]
public sealed class GeminiProviderQaTests(ApiFactory factory)
{
    private const string GeminiClientName = "IAIProvider";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    // ---------- AC1 / BR2 ----------

    [Fact]
    [Trait("REQ", "JF-175-AC1")]
    public async Task TC01_ValidGeminiAnswer_UploadReturns201WithSameProfile()
    {
        await using var host = GeminiHost.Start(factory, (_, _) => Ok(Envelope(ProfileJson())));
        var file = $"qa-jf175-{Guid.NewGuid():N}.docx";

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
    [Trait("REQ", "JF-175-AC1")]
    [Trait("REQ", "F1.4-BR2")]
    public async Task TC02_RequestShape_KeyInHeaderOnly_JsonModeWithProfileSchema()
    {
        await using var host = GeminiHost.Start(factory, (_, _) => Ok(Envelope(ProfileJson())));

        using var response = await host.UploadAsync($"qa-jf175-{Guid.NewGuid():N}.docx");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var sent = Assert.Single(host.Fake.Requests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal(
            "https://generativelanguage.googleapis.com/v1beta/models/gemini-3.5-flash-lite:generateContent",
            sent.Uri.GetLeftPart(UriPartial.Path));
        Assert.DoesNotContain(host.Key, sent.Uri.ToString(), StringComparison.Ordinal);
        Assert.Equal(host.Key, sent.Headers["x-goog-api-key"]);

        var body = JsonNode.Parse(sent.Body)!;
        Assert.Equal(UploadCvHandler.SystemPrompt, body["systemInstruction"]!["parts"]![0]!["text"]!.GetValue<string>());
        var userText = body["contents"]![0]!["parts"]![0]!["text"]!.GetValue<string>();
        Assert.Contains(host.Marker, userText, StringComparison.Ordinal);
        var config = body["generationConfig"]!;
        Assert.Equal("application/json", config["responseMimeType"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(CandidateProfileSchema.Json), config["responseJsonSchema"]));
    }

    [Fact]
    [Trait("REQ", "JF-175-AC1")]
    public async Task TC03_ModelAndMaxTokens_ComeFromConfiguration()
    {
        await using var host = GeminiHost.Start(
            factory,
            (_, _) => Ok(Envelope(ProfileJson())),
            extra: new() { ["AI:Gemini:Model"] = "gemini-qa-custom-flash", ["AI:Gemini:MaxTokens"] = "1234" });

        using var response = await host.UploadAsync($"qa-jf175-{Guid.NewGuid():N}.docx");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var sent = Assert.Single(host.Fake.Requests);
        Assert.EndsWith("/v1beta/models/gemini-qa-custom-flash:generateContent", sent.Uri.AbsolutePath, StringComparison.Ordinal);
        Assert.Equal(1234, JsonNode.Parse(sent.Body)!["generationConfig"]!["maxOutputTokens"]!.GetValue<int>());
    }

    [Fact]
    [Trait("REQ", "JF-175-AC1")]
    public async Task TC04_AnswerSplitAcrossParts_ThoughtPartIgnored()
    {
        var json = ProfileJson();
        var half = json.Length / 2;
        var envelope = new JsonObject
        {
            ["candidates"] = new JsonArray(new JsonObject
            {
                ["content"] = new JsonObject
                {
                    ["role"] = "model",
                    ["parts"] = new JsonArray(
                        new JsonObject { ["text"] = "{ not json, internal reasoning", ["thought"] = true },
                        new JsonObject { ["text"] = json[..half] },
                        new JsonObject { ["text"] = json[half..] }),
                },
                ["finishReason"] = "STOP",
            }),
        }.ToJsonString();
        await using var host = GeminiHost.Start(factory, (_, _) => Ok(envelope));

        using var response = await host.UploadAsync($"qa-jf175-{Guid.NewGuid():N}.docx");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var cv = await response.Content.ReadFromJsonAsync<CvDto>(Json);
        Assert.Equal("Zara Testperson", cv!.Profile.Data.Identity.FullName);
        Assert.Equal(1, host.Fake.Calls);
    }

    // ---------- AC2 ----------

    [Fact]
    [Trait("REQ", "JF-175-AC2")]
    public async Task TC05_TC20_NoKey_ApiStarts_UploadUnavailable_NoFallback_NoCall()
    {
        await using var host = GeminiHost.Start(factory, (_, _) => Ok(Envelope(ProfileJson())), key: string.Empty);
        var file = $"qa-jf175-{Guid.NewGuid():N}.docx";

        using var health = await host.Client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        using var response = await host.UploadAsync(file);

        await AssertProblemAsync(response, "cv_ai_unavailable");
        Assert.Equal(0, host.Fake.Calls);
        Assert.Equal(0, await host.StoredCountAsync(file));
        Assert.Contains(host.Logs.Entries, e => e.Level == LogLevel.Warning && e.Category.Contains("Gemini", StringComparison.Ordinal));
        host.AssertNoSecretsLogged();
    }

    [Fact]
    [Trait("REQ", "JF-175-AC2")]
    public async Task TC06_NoKey_ResolvedProviderIsGeminiNotStubOrAnthropic()
    {
        await using var host = GeminiHost.Start(factory, (_, _) => Ok(Envelope(ProfileJson())), key: string.Empty);

        await using var scope = host.Services.CreateAsyncScope();
        Assert.IsType<GeminiAIProvider>(scope.ServiceProvider.GetRequiredService<IAIProvider>());

        // Same check on the product's own registration, outside the test host.
        using var sp = BuildInfrastructure(new() { ["AI:Provider"] = "Gemini", ["AI:Anthropic:ApiKey"] = "qa-anthropic-fake" });
        Assert.IsType<GeminiAIProvider>(sp.GetRequiredService<IAIProvider>());
    }

    // ---------- AC3 ----------

    [Theory]
    [Trait("REQ", "JF-175-AC3")]
    [InlineData(429)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(500)]
    [InlineData(503)]
    public async Task TC07_TC08_TC09_ErrorStatus_UploadUnavailable_LogHasStatusOnly(int status)
    {
        string? marker = null;
        await using var host = GeminiHost.Start(factory, (req, h) =>
            new HttpResponseMessage((HttpStatusCode)status)
            {
                // A body that echoes the CV text: it must never reach the logs.
                Content = new StringContent($"{{\"error\":{{\"message\":\"echo {h.Marker}\"}}}}", Encoding.UTF8, "application/json"),
            });
        marker = host.Marker;
        var file = $"qa-jf175-{Guid.NewGuid():N}.docx";

        using var response = await host.UploadAsync(file);

        var body = await AssertProblemAsync(response, "cv_ai_unavailable");
        Assert.DoesNotContain(host.Key, body, StringComparison.Ordinal);
        Assert.DoesNotContain(marker, body, StringComparison.Ordinal);
        Assert.Equal(1, host.Fake.Calls);
        Assert.Equal(0, await host.StoredCountAsync(file));
        var warning = Assert.Single(host.Logs.Entries, e => e.Level == LogLevel.Warning && e.Category.EndsWith(nameof(GeminiAIProvider), StringComparison.Ordinal));
        Assert.Contains(status.ToString(System.Globalization.CultureInfo.InvariantCulture), warning.Message, StringComparison.Ordinal);
        host.AssertNoSecretsLogged();
    }

    [Fact]
    [Trait("REQ", "JF-175-AC3")]
    public async Task TC10_Timeout_UploadUnavailable_NotServerError()
    {
        await using var host = GeminiHost.Start(
            factory,
            async (_, _, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                return Ok(Envelope(ProfileJson()));
            },
            extra: new() { ["AI:Gemini:TimeoutSeconds"] = "1" });
        var file = $"qa-jf175-{Guid.NewGuid():N}.docx";

        using var response = await host.UploadAsync(file);

        await AssertProblemAsync(response, "cv_ai_unavailable");
        Assert.Equal(0, await host.StoredCountAsync(file));
        Assert.Contains(host.Logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Timeout", StringComparison.Ordinal));
        host.AssertNoSecretsLogged();
    }

    [Fact]
    [Trait("REQ", "JF-175-AC3")]
    [Trait("REQ", "F1.4-BR2")]
    public async Task TC11_SchemaInvalidOutputEveryTime_FailsAfterRetries_NothingStored()
    {
        // Ruling (plan D6, approved): schema-invalid output follows the shared retry path and ends as cv_unreadable.
        await using var host = GeminiHost.Start(factory, (_, _) => Ok(Envelope("{\"identity\":\"not an object\",\"extra\":1}")));
        var file = $"qa-jf175-{Guid.NewGuid():N}.docx";

        using var response = await host.UploadAsync(file);

        await AssertProblemAsync(response, "cv_unreadable");
        Assert.Equal(3, host.Fake.Calls);
        Assert.Equal(0, await host.StoredCountAsync(file));
        host.AssertNoSecretsLogged();
    }

    [Fact]
    [Trait("REQ", "JF-175-AC3")]
    public async Task TC12_InvalidOnceThenValid_RetrySucceeds()
    {
        await using var host = GeminiHost.Start(factory, (_, h) =>
            Ok(Envelope(h.Calls == 1 ? "{\"oops\":true}" : ProfileJson())));

        using var response = await host.UploadAsync($"qa-jf175-{Guid.NewGuid():N}.docx");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(2, host.Fake.Calls);
    }

    [Fact]
    [Trait("REQ", "JF-175-AC3")]
    public async Task TC13a_NonJsonSuccessBody_UploadUnavailable()
    {
        await using var host = GeminiHost.Start(factory, (_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>gateway page</html>", Encoding.UTF8, "text/html") });
        var file = $"qa-jf175-{Guid.NewGuid():N}.docx";

        using var response = await host.UploadAsync(file);

        await AssertProblemAsync(response, "cv_ai_unavailable");
        Assert.Equal(0, await host.StoredCountAsync(file));
        host.AssertNoSecretsLogged();
    }

    [Fact]
    [Trait("REQ", "JF-175-AC3")]
    public async Task TC13b_TransportFailure_UploadUnavailable()
    {
        await using var host = GeminiHost.Start(factory, (_, _) => throw new HttpRequestException("connection refused (fake)"));
        var file = $"qa-jf175-{Guid.NewGuid():N}.docx";

        using var response = await host.UploadAsync(file);

        await AssertProblemAsync(response, "cv_ai_unavailable");
        Assert.Equal(0, await host.StoredCountAsync(file));
        host.AssertNoSecretsLogged();
    }

    [Theory]
    [Trait("REQ", "JF-175-AC3")]
    [InlineData("{\"promptFeedback\":{\"blockReason\":\"SAFETY\"}}")]
    [InlineData("{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"{\\\"identity\\\":\"}]},\"finishReason\":\"MAX_TOKENS\"}]}")]
    [InlineData("{\"candidates\":[]}")]
    public async Task TC14_BlockedOrTruncatedAnswer_UploadFails_NotServerError(string envelope)
    {
        await using var host = GeminiHost.Start(factory, (_, _) => Ok(envelope));
        var file = $"qa-jf175-{Guid.NewGuid():N}.docx";

        using var response = await host.UploadAsync(file);

        await AssertProblemAsync(response, "cv_unreadable");
        Assert.Equal(0, await host.StoredCountAsync(file));
        host.AssertNoSecretsLogged();
    }

    // ---------- AC4 / BR3 / egress (DI only: nothing is sent) ----------

    [Fact]
    [Trait("REQ", "JF-175-AC4")]
    public void TC15_ProviderUnset_AnthropicKey_PicksAnthropic()
    {
        using var sp = BuildInfrastructure(new() { ["AI:Anthropic:ApiKey"] = "qa-anthropic-fake", ["AI:Gemini:ApiKey"] = "qa-gemini-fake" });
        Assert.IsType<AnthropicAIProvider>(sp.GetRequiredService<IAIProvider>());
    }

    [Fact]
    [Trait("REQ", "JF-175-AC4")]
    public void TC16_ProviderUnset_NoAnthropicKey_PicksStubEvenWithGeminiKey()
    {
        using var sp = BuildInfrastructure(new() { ["AI:Gemini:ApiKey"] = "qa-gemini-fake" });
        Assert.IsType<StubAIProvider>(sp.GetRequiredService<IAIProvider>());
    }

    [Theory]
    [Trait("REQ", "F1.4-BR3")]
    [InlineData("Gemini")]
    [InlineData("gemini")]
    public void TC17_ProviderSwapIsConfigurationOnly(string value)
    {
        using var sp = BuildInfrastructure(new() { ["AI:Provider"] = value, ["AI:Gemini:ApiKey"] = "qa-gemini-fake" });
        Assert.IsType<GeminiAIProvider>(sp.GetRequiredService<IAIProvider>());
    }

    [Theory]
    [Trait("REQ", "JF-175-TechNote-Egress")]
    [InlineData("https://evil.example.com/")]
    [InlineData("http://generativelanguage.googleapis.com/")]
    [InlineData("https://generativelanguage.googleapis.com.evil.example/")]
    public void TC18_BaseUrlOffAllowedHost_StartupFails_WithoutKeyInMessage(string baseUrl)
    {
        const string key = "qa-gemini-secret-should-not-leak";
        var ex = Assert.Throws<InvalidOperationException>(() => BuildInfrastructure(new()
        {
            ["AI:Provider"] = "Gemini",
            ["AI:Gemini:ApiKey"] = key,
            ["AI:Gemini:BaseUrl"] = baseUrl,
        }));
        Assert.DoesNotContain(key, ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("REQ", "JF-175-TechNote-Egress")]
    public void TC19_GeminiClient_DoesNotFollowRedirects()
    {
        using var sp = BuildInfrastructure(new() { ["AI:Provider"] = "Gemini", ["AI:Gemini:ApiKey"] = "qa-gemini-fake" });

        // Only builds the handler chain; nothing is sent.
        HttpMessageHandler? handler = sp.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(GeminiClientName);
        while (handler is DelegatingHandler delegating)
        {
            handler = delegating.InnerHandler;
        }

        var sockets = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.False(sockets.AllowAutoRedirect);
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

    private static string Envelope(string text) => new JsonObject
    {
        ["candidates"] = new JsonArray(new JsonObject
        {
            ["content"] = new JsonObject
            {
                ["role"] = "model",
                ["parts"] = new JsonArray(new JsonObject { ["text"] = text }),
            },
            ["finishReason"] = "STOP",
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

    internal sealed class FakeGemini(Func<HttpRequestMessage, FakeGemini, CancellationToken, Task<HttpResponseMessage>> respond)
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

    /// <summary>The Api with AI:Provider=Gemini and every outbound HTTP call answered by <see cref="FakeGemini"/>.</summary>
    internal sealed class GeminiHost : IAsyncDisposable
    {
        private readonly WebApplicationFactory<Program> _app;

        private GeminiHost(WebApplicationFactory<Program> app, FakeGemini fake, CapturingLoggerProvider logs, string key, string marker)
        {
            _app = app;
            Fake = fake;
            Logs = logs;
            Key = key;
            Marker = marker;
            Client = app.CreateClient();
        }

        public FakeGemini Fake { get; }

        public CapturingLoggerProvider Logs { get; }

        public string Key { get; }

        public string Marker { get; }

        public HttpClient Client { get; }

        public IServiceProvider Services => _app.Services;

        public static GeminiHost Start(
            ApiFactory factory,
            Func<HttpRequestMessage, FakeGemini, HttpResponseMessage> respond,
            string? key = null,
            Dictionary<string, string?>? extra = null) =>
            Start(factory, (r, h, _) => Task.FromResult(respond(r, h)), key, extra);

        public static GeminiHost Start(
            ApiFactory factory,
            Func<HttpRequestMessage, FakeGemini, CancellationToken, Task<HttpResponseMessage>> respond,
            string? key = null,
            Dictionary<string, string?>? extra = null)
        {
            key ??= $"qa-fake-gemini-key-{Guid.NewGuid():N}";
            var marker = $"QAMARKER{Guid.NewGuid():N}";
            var fake = new FakeGemini(respond) { Marker = marker };
            var logs = new CapturingLoggerProvider();

            var settings = new Dictionary<string, string?>
            {
                ["AI:Provider"] = "Gemini",
                ["AI:Gemini:ApiKey"] = key,
                // Never pick up a developer key for the other provider either.
                ["AI:Anthropic:ApiKey"] = string.Empty,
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
                    // ApiFactory swaps IAIProvider for a scripted fake; put back the product's own registration
                    // for these settings, taken from AddInfrastructure itself.
                    services.RemoveAll<IAIProvider>();
                    var probe = new Dictionary<string, string?>(settings) { ["ConnectionStrings:JobsFinder"] = "Host=qa.invalid" };
                    var real = new ServiceCollection();
                    real.AddInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(probe).Build());
                    foreach (var descriptor in real.Where(d => d.ServiceType == typeof(IAIProvider)))
                    {
                        services.Add(descriptor);
                    }

                    // No outbound network for any client: every primary handler is the fake.
                    services.ConfigureAll<HttpClientFactoryOptions>(o =>
                        o.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = fake));
                    services.AddSingleton<ILoggerProvider>(logs);
                });
            });

            var host = new GeminiHost(app, fake, logs, key, marker);
            host.AssertWiredToFake(settings);
            return host;
        }

        /// <summary>Guard before any request: the Api really runs Gemini with our key, and the client ends in the fake.</summary>
        private void AssertWiredToFake(Dictionary<string, string?> settings)
        {
            var options = Services.GetRequiredService<AIOptions>();
            Assert.Equal(AIProviderKind.Gemini, options.Provider);
            Assert.Equal(settings["AI:Gemini:ApiKey"] ?? string.Empty, options.Gemini.ApiKey ?? string.Empty);

            HttpMessageHandler? handler = Services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(GeminiClientName);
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
