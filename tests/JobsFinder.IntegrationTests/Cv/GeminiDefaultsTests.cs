using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Cv;
using JobsFinder.Domain.Cv;
using JobsFinder.Infrastructure;
using JobsFinder.Infrastructure.Ai;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JobsFinder.IntegrationTests.Cv;

/// <summary>
/// JF-179: Gemini defaults after Google retired gemini-2.5-flash. Fake HTTP handlers and made-up keys only; the real
/// Gemini API is never called. No Docker needed.
/// </summary>
public class GeminiDefaultsTests
{
    internal const string CurrentDefaultModel = "gemini-3.5-flash-lite";
    internal const string RetiredModel = "gemini-2.5-flash";

    private const string FakeKey = "fake-gemini-key-jf179";
    private const string CvText = "Made Up Person\nmade.up@example.invalid\nJF179-CV-SENTINEL";
    private const string BodySentinel = "JF179-RESPONSE-BODY-SENTINEL";

    private static AIJsonRequest Request() =>
        new(UploadCvHandler.SystemPrompt, CvText, CandidateProfileSchema.Json, CandidateProfileSchema.Name);

    [Fact]
    [Trait("REQ", "JF-179-AC2")]
    [Trait("REQ", "F1.4-BR3")]
    public void Defaults_GeminiModel_IsCurrentModelInOptionsAndAppsettings_JF179_AC2()
    {
        Assert.Equal(CurrentDefaultModel, new GeminiOptions().Model);

        using var settings = JsonDocument.Parse(File.ReadAllText(ApiSettingsPath("appsettings.json")));
        var configured = settings.RootElement.GetProperty("AI").GetProperty("Gemini").GetProperty("Model").GetString();
        Assert.Equal(CurrentDefaultModel, configured);
        Assert.NotEqual(RetiredModel, configured);
    }

    [Fact]
    [Trait("REQ", "JF-179-AC3")]
    public void Defaults_GeminiThinkingSettings_AreUnset_JF179_AC3()
    {
        var options = new GeminiOptions();

        Assert.Null(options.ThinkingBudget);
        Assert.Null(options.ThinkingLevel);

        using var settings = JsonDocument.Parse(File.ReadAllText(ApiSettingsPath("appsettings.json")));
        var gemini = settings.RootElement.GetProperty("AI").GetProperty("Gemini");
        Assert.DoesNotContain(
            gemini.EnumerateObject(),
            p => p.Name.StartsWith("Thinking", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    [Trait("REQ", "JF-179-AC3")]
    public void BuildBody_DefaultOptions_OmitsThinkingConfig_JF179_AC3()
    {
        var body = GeminiAIProvider.BuildBody(Request(), new GeminiOptions());

        Assert.Null(body["generationConfig"]!["thinkingConfig"]);
    }

    [Fact]
    [Trait("REQ", "JF-179-AC3")]
    public void BuildBody_ExplicitThinkingBudget_SendsOnlyBudget_JF179_AC3()
    {
        var body = GeminiAIProvider.BuildBody(Request(), new GeminiOptions { ThinkingBudget = 1024 });

        var thinking = body["generationConfig"]!["thinkingConfig"]!.AsObject();
        Assert.Equal(1024, thinking["thinkingBudget"]!.GetValue<int>());
        Assert.False(thinking.ContainsKey("thinkingLevel"));
    }

    [Fact]
    [Trait("REQ", "JF-179-AC3")]
    public void BuildBody_ExplicitThinkingLevel_SendsOnlyLevel_JF179_AC3()
    {
        var body = GeminiAIProvider.BuildBody(Request(), new GeminiOptions { ThinkingLevel = " low " });

        var thinking = body["generationConfig"]!["thinkingConfig"]!.AsObject();
        Assert.Equal("low", thinking["thinkingLevel"]!.GetValue<string>());
        Assert.False(thinking.ContainsKey("thinkingBudget"));
    }

    [Theory]
    [Trait("REQ", "JF-179-AC3")]
    [InlineData("")]
    [InlineData("   ")]
    public void BuildBody_BlankThinkingLevel_OmitsThinkingConfig_JF179_AC3(string level)
    {
        var body = GeminiAIProvider.BuildBody(Request(), new GeminiOptions { ThinkingLevel = level });

        Assert.Null(body["generationConfig"]!["thinkingConfig"]);
    }

    [Fact]
    [Trait("REQ", "JF-179-AC3")]
    public void AddInfrastructure_EmptyThinkingBudgetSetting_BindsToNull_JF179_AC3()
    {
        // The demo workaround (--AI:Gemini:ThinkingBudget=) must still mean "not sent".
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AI:Provider"] = "Gemini",
                ["AI:Gemini:ThinkingBudget"] = string.Empty,
                ["ConnectionStrings:JobsFinder"] = "Host=unused",
            })
            .Build();
        using var provider = new ServiceCollection().AddLogging().AddInfrastructure(configuration).BuildServiceProvider();

        Assert.Null(provider.GetRequiredService<AIOptions>().Gemini.ThinkingBudget);
    }

    [Fact]
    [Trait("REQ", "JF-179-AC4")]
    public async Task GeminiProvider_ExplicitThinkingRejected400_ThrowsAndLogsOnlyStatus_JF179_AC4()
    {
        var logger = new CapturingLogger<GeminiAIProvider>();
        var handler = new RecordingHandler(_ => Rejected());
        var sut = Create(handler, new GeminiOptions { ApiKey = FakeKey, ThinkingBudget = 0 }, logger);

        var e = await Assert.ThrowsAsync<AIProviderException>(() => sut.CompleteJsonAsync(Request(), CancellationToken.None));

        // The explicit setting really was sent, and the rejection is logged as status + label only.
        Assert.Equal(0, JsonNode.Parse(Assert.Single(handler.Bodies))!["generationConfig"]!["thinkingConfig"]!["thinkingBudget"]!.GetValue<int>());
        Assert.Equal("Gemini API returned HTTP 400 (BadRequest)", Assert.Single(logger.Messages));
        foreach (var text in logger.Messages.Append(e.Message))
        {
            Assert.DoesNotContain(FakeKey, text, StringComparison.Ordinal);
            Assert.DoesNotContain("JF179-CV-SENTINEL", text, StringComparison.Ordinal);
            Assert.DoesNotContain(BodySentinel, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("REQ", "JF-179-AC4")]
    public async Task UploadCv_GeminiThinkingRejected_ReturnsAIUnavailable_JF179_AC4()
    {
        var sut = new UploadCvHandler(
            new NoCvRepository(),
            new NoUnitOfWork(),
            new UploadCvValidator(),
            new TextExtractor(),
            Create(new RecordingHandler(_ => Rejected()), new GeminiOptions { ApiKey = FakeKey, ThinkingLevel = "unsupported" }),
            new CvParsingSettings(),
            TimeProvider.System);

        var result = await sut.HandleAsync(new UploadCvCommand("cv.pdf", [1, 2, 3]), CancellationToken.None);

        Assert.Equal(CvErrors.AIUnavailable, result.Error);
    }

    [Fact]
    [Trait("REQ", "JF-179-TechNote-StartupLog")]
    public async Task AIProviderStartupLog_LogsProviderAndModelNotKey_JF179()
    {
        var logger = new CapturingLogger<AIProviderStartupLog>();
        var options = new AIOptions { Provider = AIProviderKind.Gemini, Gemini = new GeminiOptions { ApiKey = FakeKey } };

        await new AIProviderStartupLog(options, logger).StartAsync(CancellationToken.None);

        var message = Assert.Single(logger.Messages);
        Assert.Equal($"AI provider Gemini configured with model {CurrentDefaultModel}", message);
        Assert.DoesNotContain(FakeKey, message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("REQ", "JF-179-TechNote-StartupLog")]
    public void AddInfrastructure_RegistersAIProviderStartupLog_JF179()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:JobsFinder"] = "Host=unused" })
            .Build();
        var services = new ServiceCollection().AddLogging().AddInfrastructure(configuration);

        Assert.Contains(
            services,
            d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(AIProviderStartupLog));
    }

    internal static string ApiSettingsPath(string file)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "JobsFinder.slnx")))
        {
            dir = dir.Parent;
        }

        return Path.Combine(dir!.FullName, "src", "JobsFinder.Api", file);
    }

    /// <summary>A Gemini-style 400 whose body echoes the key and a sentinel, to prove neither reaches the log.</summary>
    internal static HttpResponseMessage Rejected() => new(HttpStatusCode.BadRequest)
    {
        Content = new StringContent(
            new JsonObject
            {
                ["error"] = new JsonObject
                {
                    ["code"] = 400,
                    ["message"] = $"{BodySentinel} {FakeKey} thinking setting not supported",
                    ["status"] = "INVALID_ARGUMENT",
                },
            }.ToJsonString(),
            Encoding.UTF8,
            "application/json"),
    };

    private static GeminiAIProvider Create(HttpMessageHandler handler, GeminiOptions gemini, ILogger<GeminiAIProvider>? logger = null)
    {
        var options = new AIOptions { Provider = AIProviderKind.Gemini, Gemini = gemini };
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://gemini.test/") };
        return new GeminiAIProvider(http, options, logger ?? NullLogger<GeminiAIProvider>.Instance);
    }

    internal sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public ConcurrentQueue<Uri> Uris { get; } = new();

        public ConcurrentQueue<string> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uris.Enqueue(request.RequestUri!);
            Bodies.Enqueue(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
            return respond(request);
        }
    }

    internal sealed class CapturingLogger<T> : ILogger<T>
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

/// <summary>
/// JF-179 through the real Api and database (Docker): AI:Provider=Gemini plus a made-up key and nothing else, so the
/// model and thinking settings come from appsettings.json and the option defaults. Every outbound HTTP call is
/// answered by a fake handler; the real Gemini API is never called.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class GeminiDefaultsApiTests(ApiFactory factory)
{
    private const string FakeKey = "fake-gemini-key-jf179-api";

    [Fact]
    [Trait("REQ", "JF-179-AC1")]
    [Trait("REQ", "JF-179-AC2")]
    [Trait("REQ", "JF-179-AC3")]
    public async Task UploadCv_GeminiPlainDefaults_Returns201AndCallsDefaultModelWithoutThinkingConfig_JF179_AC1()
    {
        var profile = JsonSerializer.Serialize(CandidateProfileDataDto.Empty, CandidateProfileSchema.SerializerOptions);
        var fake = new GeminiDefaultsTests.RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(Answer(profile), Encoding.UTF8, "application/json"),
        });
        await using var app = StartGemini(fake, extra: []);

        using var response = await UploadAsync(app, $"jf179-defaults-{Guid.NewGuid():N}.pdf");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var uri = Assert.Single(fake.Uris);
        Assert.Equal(
            $"https://{GeminiOptions.AllowedHost}/v1beta/models/{GeminiDefaultsTests.CurrentDefaultModel}:generateContent",
            uri.GetLeftPart(UriPartial.Path));
        var body = JsonNode.Parse(Assert.Single(fake.Bodies))!;
        Assert.Null(body["generationConfig"]!["thinkingConfig"]);
    }

    [Fact]
    [Trait("REQ", "JF-179-AC4")]
    public async Task UploadCv_GeminiExplicitThinkingRejected_ReturnsAIUnavailableAndLogsOnlyStatus_JF179_AC4()
    {
        var fake = new GeminiDefaultsTests.RecordingHandler(_ => GeminiDefaultsTests.Rejected());
        var logs = new ListLoggerProvider();
        await using var app = StartGemini(fake, extra: new() { ["AI:Gemini:ThinkingBudget"] = "0" }, logs);

        using var response = await UploadAsync(app, $"jf179-rejected-{Guid.NewGuid():N}.pdf");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("cv_ai_unavailable", problem.RootElement.GetProperty("code").GetString());

        Assert.All(fake.Bodies, b => Assert.Equal(
            0, JsonNode.Parse(b)!["generationConfig"]!["thinkingConfig"]!["thinkingBudget"]!.GetValue<int>()));
        var providerLogs = logs.Entries.Where(e => e.Category.EndsWith(nameof(GeminiAIProvider), StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(providerLogs);
        Assert.All(providerLogs, e => Assert.Equal("Gemini API returned HTTP 400 (BadRequest)", e.Message));
        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains(FakeKey, StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains(CvFixtures.CvLines[0], StringComparison.Ordinal));
    }

    private static string Answer(string text) => new JsonObject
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

    private static async Task<HttpResponseMessage> UploadAsync(WebApplicationFactory<Program> app, string fileName)
    {
        using var client = app.CreateClient();
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(CvFixtures.TextPdf());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", fileName);
        return await client.PostAsync(new Uri("/api/cv", UriKind.Relative), form);
    }

    /// <summary>The Api with AI:Provider=Gemini, a made-up key and only <paramref name="extra"/> on top of appsettings.json.</summary>
    private WebApplicationFactory<Program> StartGemini(
        HttpMessageHandler fake, Dictionary<string, string?> extra, ListLoggerProvider? logs = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["AI:Provider"] = "Gemini",
            ["AI:Gemini:ApiKey"] = FakeKey,
            ["AI:Anthropic:ApiKey"] = string.Empty,
        };
        foreach (var (k, v) in extra)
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
                // ApiFactory swaps IAIProvider for a scripted fake; restore the product's own Gemini registration.
                services.RemoveAll<IAIProvider>();
                var probe = new Dictionary<string, string?>(settings) { ["ConnectionStrings:JobsFinder"] = "Host=unused" };
                var real = new ServiceCollection();
                real.AddInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(probe).Build());
                foreach (var descriptor in real.Where(d => d.ServiceType == typeof(IAIProvider)))
                {
                    services.Add(descriptor);
                }

                // No outbound network: every client's primary handler is the fake.
                services.ConfigureAll<HttpClientFactoryOptions>(o =>
                    o.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = fake));
                if (logs is not null)
                {
                    services.AddSingleton<ILoggerProvider>(logs);
                }
            });
        });

        // Guard: the Api really resolves the Gemini adapter, with the model left to appsettings.json.
        using var scope = app.Services.CreateScope();
        Assert.IsType<GeminiAIProvider>(scope.ServiceProvider.GetRequiredService<IAIProvider>());
        Assert.Equal(GeminiDefaultsTests.CurrentDefaultModel, app.Services.GetRequiredService<AIOptions>().Gemini.Model);
        return app;
    }

    private sealed record LogEntry(string Category, string Message);

    private sealed class ListLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<LogEntry> _entries = new();

        public IReadOnlyList<LogEntry> Entries => [.. _entries];

        public ILogger CreateLogger(string categoryName) => new Logger(_entries, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(ConcurrentQueue<LogEntry> entries, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var text = formatter(state, exception);
                if (exception is not null)
                {
                    text += " | " + exception;
                }

                entries.Enqueue(new LogEntry(category, text));
            }
        }
    }
}
