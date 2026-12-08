using System.Text.Json.Nodes;
using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Matching;
using JobsFinder.Application.Tailoring;

namespace JobsFinder.UnitTests.Application.Agent;

/// <summary>Model answers are schema-validated JSON, routed to the right class of model (F1.4-BR2, D1).</summary>
[Trait("REQ", "F1.4-BR2")]
public sealed class AIJsonContractTests
{
    [Fact]
    public void MatchResultContract_ValidJson_Parses_F1_4_BR2()
    {
        var result = MatchResultSchema.Contract.Parse("""{"score":82,"reasons":["C# 5y"],"gaps":["Kubernetes"],"recommend":true}""");

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        Assert.Equal(82, result.Value!.Score);
        Assert.Equal(["Kubernetes"], result.Value.Gaps);
    }

    [Theory]
    [InlineData("""{"score":82,"reasons":[],"gaps":[]}""")]
    [InlineData("""{"score":82,"reasons":[],"gaps":[],"recommend":true,"salary":100}""")]
    [InlineData("""{"score":"high","reasons":[],"gaps":[],"recommend":true}""")]
    [InlineData("""{"score":82,"reasons":null,"gaps":[],"recommend":true}""")]
    [InlineData("not json")]
    [InlineData("")]
    public void MatchResultContract_JsonNotMatchingSchema_Rejected_F1_4_BR2(string json)
    {
        var result = MatchResultSchema.Contract.Parse(json);

        Assert.False(result.IsValid);
        Assert.NotEmpty(result.Errors);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(101)]
    public void MatchResultContract_ScoreOutOfRange_Rejected_F1_4_BR2(int score)
    {
        var result = MatchResultSchema.Contract.Parse($$"""{"score":{{score}},"reasons":[],"gaps":[],"recommend":false}""");

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.StartsWith("Score", StringComparison.Ordinal));
    }

    [Fact]
    public void ScreeningAnswerContract_AnswerWithoutEvidence_Rejected_F1_4_BR2()
    {
        var result = TailoringSchemas.ScreeningAnswer.Parse("""{"question":"Notice?","answer":"One month","sourceEvidence":null}""");

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.StartsWith("SourceEvidence", StringComparison.Ordinal));
    }

    [Fact]
    public void ScreeningAnswerContract_NeedsHuman_ParsesAsNeedsHuman_F1_4_BR2()
    {
        var result = TailoringSchemas.ScreeningAnswer.Parse("""{"question":"Why us?","answer":null,"sourceEvidence":null}""");

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        Assert.True(TailoringSchemas.NeedsHuman(result.Value!));
    }

    [Fact]
    public void TailoredCvContract_ValidJson_Parses_F1_4_BR2()
    {
        var result = TailoringSchemas.TailoredCv.Parse("""{"summary":"Engineer.","highlights":["Shipped X"],"skills":["C#"]}""");

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
    }

    [Fact]
    public void Contracts_SchemaJson_IsClosedObjectWithRequiredFields_F1_4_BR2()
    {
        foreach (var (schemaJson, required) in new[]
        {
            (MatchResultSchema.Contract.SchemaJson, new[] { "score", "reasons", "gaps", "recommend" }),
            (TailoringSchemas.TailoredCv.SchemaJson, ["summary", "highlights", "skills"]),
            (TailoringSchemas.ScreeningAnswer.SchemaJson, ["question", "answer", "sourceEvidence"]),
        })
        {
            var schema = JsonNode.Parse(schemaJson)!.AsObject();
            Assert.Equal("object", schema["type"]!.GetValue<string>());
            Assert.False(schema["additionalProperties"]!.GetValue<bool>());
            Assert.Equal(required, schema["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        }
    }

    [Theory]
    [InlineData(AITask.FitScoring, AIModelTier.Standard)]
    [InlineData(AITask.FormFields, AIModelTier.Standard)]
    [InlineData(AITask.ProfileExtraction, AIModelTier.Standard)]
    [InlineData(AITask.Tailoring, AIModelTier.Advanced)]
    [InlineData(AITask.DifficultAnswer, AIModelTier.Advanced)]
    public void TierFor_RoutesTasksPerD1_F1_4_BR2(AITask task, AIModelTier expected) =>
        Assert.Equal(expected, AIModelRouting.TierFor(task));

    [Fact]
    public void AIJsonRequest_DefaultsToStandardTier_F1_4_BR2() =>
        Assert.Equal(AIModelTier.Standard, new AIJsonRequest("s", "u", "{}", "x").Tier);
}
