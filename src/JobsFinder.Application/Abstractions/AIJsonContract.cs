using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using FluentValidation;

namespace JobsFinder.Application.Abstractions;

/// <summary>
/// The JSON contract of one kind of model answer (F1.4-BR2). The schema sent to the model is generated from
/// <typeparamref name="TDto"/>, and <see cref="Parse"/> enforces it before the loop acts on the answer: strict
/// deserialization (required members, nullability, no unknown properties) followed by the validator's business rules.
/// </summary>
public sealed class AIJsonContract<TDto>
    where TDto : class
{
    private readonly IValidator<TDto>? _validator;

    public AIJsonContract(string name, IValidator<TDto>? validator = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
        _validator = validator;
        SchemaJson = BuildSchema().ToJsonString();
    }

    /// <summary>Serializer options for model output: camelCase, string enums, strict.</summary>
    public static JsonSerializerOptions SerializerOptions { get; } = CreateOptions();

    /// <summary>Short identifier sent as the schema name.</summary>
    public string Name { get; }

    /// <summary>The schema sent to the model, as JSON text. Every object is closed (no additional properties).</summary>
    public string SchemaJson { get; }

    public AIJsonParseResult<TDto> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return AIJsonParseResult<TDto>.Invalid(["The response was empty."]);
        }

        TDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<TDto>(json, SerializerOptions);
        }
        catch (JsonException e)
        {
            return AIJsonParseResult<TDto>.Invalid([$"The response does not match the schema: {e.Message}"]);
        }

        if (dto is null)
        {
            return AIJsonParseResult<TDto>.Invalid(["The response was null."]);
        }

        if (_validator is null)
        {
            return AIJsonParseResult<TDto>.Valid(dto);
        }

        var validation = _validator.Validate(dto);
        return validation.IsValid
            ? AIJsonParseResult<TDto>.Valid(dto)
            : AIJsonParseResult<TDto>.Invalid([.. validation.Errors.Select(e => $"{e.PropertyName}: {e.ErrorMessage}")]);
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
            Converters = { new JsonStringEnumConverter() },
        };
        options.MakeReadOnly();
        return options;
    }

    private static JsonNode BuildSchema()
    {
        var exporterOptions = new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true,
            TransformSchemaNode = (_, node) =>
            {
                // The model must not invent extra fields: close every object.
                if (node is JsonObject obj && obj.ContainsKey("properties"))
                {
                    obj["additionalProperties"] = false;
                }

                return node;
            },
        };

        return SerializerOptions.GetJsonSchemaAsNode(typeof(TDto), exporterOptions);
    }
}

public sealed record AIJsonParseResult<TDto>(TDto? Value, IReadOnlyList<string> Errors)
    where TDto : class
{
    public bool IsValid => Value is not null;

    public static AIJsonParseResult<TDto> Valid(TDto value) => new(value, []);

    public static AIJsonParseResult<TDto> Invalid(IReadOnlyList<string> errors) => new(null, errors);
}
