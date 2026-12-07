using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using JobsFinder.Infrastructure.Ai;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Host = JobsFinder.IntegrationTests.QA.JF175.GeminiProviderQaTests.GeminiHost;

namespace JobsFinder.IntegrationTests.QA.JF179;

/// <summary>
/// Independent QA of JF-179 (Gemini defaults). Reuses the JF-175 QA host: real Api + database, every outbound
/// HttpClient answered by a fake handler, so the real Gemini API is never called. CV content is made up.
/// </summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "QA")]
public sealed class GeminiDefaultsQaTests(ApiFactory factory)
{
    private const string DefaultModel = "gemini-3.5-flash-lite";

    private static string ApiAppsettingsPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "JobsFinder.slnx")))
            {
                return Path.Combine(dir.FullName, "src", "JobsFinder.Api", "appsettings.json");
            }
        }

        throw new InvalidOperationException("JobsFinder.slnx not found above " + AppContext.BaseDirectory);
    }

    private static HttpResponseMessage Ok() => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            new JsonObject
            {
                ["candidates"] = new JsonArray(new JsonObject
                {
                    ["content"] = new JsonObject
                    {
                        ["role"] = "model",
                        ["parts"] = new JsonArray(new JsonObject
                        {
                            ["text"] = JsonSerializer.Serialize(
                                JobsFinder.Application.Cv.CandidateProfileDataDto.Empty with
                                {
                                    Identity = new JobsFinder.Application.Cv.ProfileIdentityDto("Zara Testperson", "Imaginary Engineer"),
                                },
                                JobsFinder.Application.Cv.CandidateProfileSchema.SerializerOptions),
                        }),
                    },
                    ["finishReason"] = "STOP",
                }),
            }.ToJsonString(),
            Encoding.UTF8,
            "application/json"),
    };

    private static JsonNode GenerationConfig(Host host) =>
        JsonNode.Parse(Assert.Single(host.Fake.Requests).Body)!["generationConfig"]!;

    [Fact]
    [Trait("REQ", "JF-179-AC1")]
    public async Task TC01_PlainStart_OnlyProviderAndKey_UploadReturns201_ToDefaultModel()
    {
        await using var host = Host.Start(factory, (_, _) => Ok());

        using var response = await host.UploadAsync($"qa-jf179-{Guid.NewGuid():N}.docx");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var sent = Assert.Single(host.Fake.Requests);
        Assert.EndsWith($"/v1beta/models/{DefaultModel}:generateContent", sent.Uri.AbsolutePath, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("REQ", "JF-179-AC3")]
    public async Task TC02_PlainStart_SendsNoThinkingConfigAtAll()
    {
        await using var host = Host.Start(factory, (_, _) => Ok());

        using var response = await host.UploadAsync($"qa-jf179-{Guid.NewGuid():N}.docx");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var sent = Assert.Single(host.Fake.Requests);
        Assert.DoesNotContain("thinking", sent.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Null(GenerationConfig(host)["thinkingConfig"]);
        Assert.DoesNotContain(host.Key, sent.Uri.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("REQ", "JF-179-AC2")]
    public void TC03_DefaultModel_InAppsettingsAndCode_IsCurrentNotRetired()
    {
        // Read the Api's own file: the test output holds whichever appsettings.json was copied last (Api or Worker).
        var path = ApiAppsettingsPath();
        var config = new ConfigurationBuilder().AddJsonFile(path, optional: false).Build();
        var configured = config["AI:Gemini:Model"];
        Assert.Equal(DefaultModel, configured);
        Assert.Equal(DefaultModel, new GeminiOptions().Model);
        Assert.Null(new GeminiOptions().ThinkingBudget);
        Assert.Null(new GeminiOptions().ThinkingLevel);
        Assert.DoesNotContain("2.5", configured, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("REQ", "JF-179-AC3")]
    [InlineData("")]
    [InlineData("   ")]
    public async Task TC04_BlankThinkingSettings_SendNoThinkingConfig(string blank)
    {
        await using var host = Host.Start(
            factory,
            (_, _) => Ok(),
            extra: new()
            {
                // A whitespace-only budget is not a number and fails config binding (pre-existing behaviour);
                // blank means the empty string, as in `AI__Gemini__ThinkingBudget=`.
                ["AI:Gemini:ThinkingBudget"] = string.Empty,
                ["AI:Gemini:ThinkingLevel"] = blank,
            });

        using var response = await host.UploadAsync($"qa-jf179-{Guid.NewGuid():N}.docx");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Null(GenerationConfig(host)["thinkingConfig"]);
    }

    [Fact]
    [Trait("REQ", "JF-179-AC3")]
    public async Task TC05_ExplicitBudgetZero_IsSent()
    {
        await using var host = Host.Start(factory, (_, _) => Ok(), extra: new() { ["AI:Gemini:ThinkingBudget"] = "0" });

        using var response = await host.UploadAsync($"qa-jf179-{Guid.NewGuid():N}.docx");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var tc = GenerationConfig(host)["thinkingConfig"]!;
        Assert.Equal(0, tc["thinkingBudget"]!.GetValue<int>());
        Assert.Null(tc["thinkingLevel"]);
    }

    [Fact]
    [Trait("REQ", "JF-179-AC3")]
    public async Task TC06_ExplicitLevel_IsSentTrimmed_WithoutBudget()
    {
        await using var host = Host.Start(factory, (_, _) => Ok(), extra: new() { ["AI:Gemini:ThinkingLevel"] = " low " });

        using var response = await host.UploadAsync($"qa-jf179-{Guid.NewGuid():N}.docx");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var tc = GenerationConfig(host)["thinkingConfig"]!;
        Assert.Equal("low", tc["thinkingLevel"]!.GetValue<string>());
        Assert.Null(tc["thinkingBudget"]);
    }

    [Fact]
    [Trait("REQ", "JF-179-AC3")]
    public async Task TC07_BudgetAndLevelTogether_BothSent()
    {
        await using var host = Host.Start(
            factory,
            (_, _) => Ok(),
            extra: new() { ["AI:Gemini:ThinkingBudget"] = "128", ["AI:Gemini:ThinkingLevel"] = "minimal" });

        using var response = await host.UploadAsync($"qa-jf179-{Guid.NewGuid():N}.docx");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var tc = GenerationConfig(host)["thinkingConfig"]!;
        Assert.Equal(128, tc["thinkingBudget"]!.GetValue<int>());
        Assert.Equal("minimal", tc["thinkingLevel"]!.GetValue<string>());
    }

    [Fact]
    [Trait("REQ", "JF-179-AC4")]
    public async Task TC08_ExplicitBudgetRejectedWith400_UploadUnavailable_LogHasStatusAndLabelOnly()
    {
        await using var host = Host.Start(
            factory,
            (_, h) => new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent($"{{\"error\":{{\"message\":\"Budget 0 invalid echo {h.Marker}\"}}}}", Encoding.UTF8, "application/json"),
            },
            extra: new() { ["AI:Gemini:ThinkingBudget"] = "0" });
        var file = $"qa-jf179-{Guid.NewGuid():N}.docx";

        using var response = await host.UploadAsync(file);

        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("cv_ai_unavailable", JsonDocument.Parse(text).RootElement.GetProperty("code").GetString());
        Assert.DoesNotContain(host.Key, text, StringComparison.Ordinal);
        Assert.Equal(1, host.Fake.Calls);
        Assert.Equal(0, await host.StoredCountAsync(file));
        var warning = Assert.Single(
            host.Logs.Entries,
            e => e.Level == LogLevel.Warning && e.Category.Contains("Gemini", StringComparison.Ordinal));
        Assert.Contains("400", warning.Message, StringComparison.Ordinal);
        Assert.Contains("BadRequest", warning.Message, StringComparison.OrdinalIgnoreCase);
        host.AssertNoSecretsLogged();
    }

    [Fact]
    [Trait("REQ", "JF-179-AC4")]
    public async Task TC09_Default404RetiredModel_UploadUnavailable_NoFallbackProvider()
    {
        await using var host = Host.Start(factory, (_, _) => new HttpResponseMessage(HttpStatusCode.NotFound));
        var file = $"qa-jf179-{Guid.NewGuid():N}.docx";

        using var response = await host.UploadAsync(file);

        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("cv_ai_unavailable", JsonDocument.Parse(text).RootElement.GetProperty("code").GetString());
        Assert.Equal(1, host.Fake.Calls);
        Assert.All(host.Fake.Requests, r => Assert.Equal("generativelanguage.googleapis.com", r.Uri.Host));
        Assert.Equal(0, await host.StoredCountAsync(file));
        host.AssertNoSecretsLogged();
    }

    [Fact]
    [Trait("REQ", "F1.4-BR3")]
    public async Task TC10_ModelOverride_IsConfigurationOnly()
    {
        await using var host = Host.Start(factory, (_, _) => Ok(), extra: new() { ["AI:Gemini:Model"] = "gemini-qa-override" });

        using var response = await host.UploadAsync($"qa-jf179-{Guid.NewGuid():N}.docx");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.EndsWith("/models/gemini-qa-override:generateContent", Assert.Single(host.Fake.Requests).Uri.AbsolutePath, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("REQ", "JF-179-Notes")]
    public async Task TC11_StartupLog_NamesProviderAndModel_NoKey()
    {
        await using var host = Host.Start(factory, (_, _) => Ok());

        var entry = Assert.Single(host.Logs.Entries, e => e.Message.Contains("configured with model", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("Gemini", entry.Message, StringComparison.Ordinal);
        Assert.Contains(DefaultModel, entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(host.Key, entry.Message, StringComparison.Ordinal);
        await Task.CompletedTask;
    }
}
