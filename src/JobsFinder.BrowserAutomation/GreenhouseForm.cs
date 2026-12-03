using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using JobsFinder.Application.Applying;
using JobsFinder.Domain.Applying;
using Microsoft.Playwright;

namespace JobsFinder.BrowserAutomation;

/// <summary>The Greenhouse adapter: finds the form of a public board page and reads one step of it.</summary>
internal sealed class GreenhouseForm
{
    private const int MaxFields = 100;
    private const int MaxOptions = 100;
    private const int MaxOptionLength = 100;

    private static readonly HashSet<string> FileButtonLabels =
        [string.Empty, "attach", "attach file", "upload", "upload file", "choose file", "select file", "browse"];

    private static readonly string ReadStep = Scripts.Load("read-step.js");

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly Dictionary<string, (FormField Field, IElementHandle Element)> _fields;

    private GreenhouseForm(
        Dictionary<string, (FormField Field, IElementHandle Element)> fields,
        FormStepEnd end,
        IElementHandle? next,
        string signature,
        ApplyReason? handOff)
    {
        _fields = fields;
        End = end;
        Next = next;
        Signature = signature;
        HandOff = handOff;
    }

    public IReadOnlyList<FormField> Fields => [.. _fields.Values.Select(f => f.Field)];

    public FormStepEnd End { get; }

    /// <summary>The one control that plainly means "next"; set only when the step ends that way.</summary>
    public IElementHandle? Next { get; }

    /// <summary>What is asked and how the step ends, without what is filled in.</summary>
    public string Signature { get; }

    /// <summary>A CAPTCHA or a login wall on the page (F0.3-AC3, BR3).</summary>
    public ApplyReason? HandOff { get; }

    /// <summary>Whether the page has a form, and whether it has something the candidate has to deal with. Form or not.</summary>
    public static async Task<(bool Found, ApplyReason? HandOff)> InspectAsync(IPage page)
    {
        var meta = (await EvaluateAsync(page)).Meta;
        return (meta.Found, HandOffOf(meta));
    }

    /// <summary>
    /// Throws <see cref="BrowserAutomationException"/> when there is no form, or no way on and no way to submit. A page with a
    /// hand-off is returned without its fields: nothing on it is to be touched.
    /// </summary>
    public static async Task<GreenhouseForm> ReadAsync(IPage page)
    {
        var (meta, result) = await EvaluateAsync(page);
        if (HandOffOf(meta) is { } handOff)
        {
            return new GreenhouseForm([], meta.End, null, SignatureOf(meta), handOff);
        }

        if (!meta.Found || meta.End == FormStepEnd.None || meta.Fields.Count > MaxFields)
        {
            throw new BrowserAutomationException(ApplyReason.FormNotRecognised);
        }

        var elements = await (await result.GetPropertyAsync("elements")).GetPropertiesAsync();
        var fields = new Dictionary<string, (FormField, IElementHandle)>();
        var seen = new Dictionary<string, int>();
        for (var i = 0; i < meta.Fields.Count; i++)
        {
            var id = i.ToString(CultureInfo.InvariantCulture);

            // Never leave one out: a page that breaks the script must not make a question disappear.
            if (!elements.TryGetValue(id, out var handle) || handle.AsElement() is not { } element)
            {
                throw new BrowserAutomationException(ApplyReason.FormNotRecognised);
            }

            var name = $"{meta.Fields[i].Kind}|{meta.Fields[i].Name}|{meta.Fields[i].Label}";
            seen[name] = seen.GetValueOrDefault(name) + 1;
            fields[id] = (ToField(id, $"{name}|{seen[name]}", meta.Fields[i]), element);
        }

        var next = meta.End == FormStepEnd.Next ? (await result.GetPropertyAsync("next")).AsElement() : null;
        return new GreenhouseForm(fields, meta.End, next, SignatureOf(meta), null);
    }

    /// <summary>The signature of the step now on the page, or null when there is no form.</summary>
    public static async Task<string?> ReadSignatureAsync(IPage page)
    {
        var (meta, _) = await EvaluateAsync(page);
        return meta.Found ? SignatureOf(meta) : null;
    }

    public IElementHandle? FindByKey(string key) =>
        _fields.Values.Where(f => f.Field.Key == key).Select(f => f.Element).FirstOrDefault();

    public (FormField Field, IElementHandle Element) Get(string fieldId) =>
        _fields.TryGetValue(fieldId, out var field)
            ? field
            : throw new ArgumentException("The field does not belong to the current step.", nameof(fieldId));

    private static async Task<(StepMeta Meta, IJSHandle Result)> EvaluateAsync(IPage page)
    {
        var result = await page.EvaluateHandleAsync(ReadStep);
        var json = await (await result.GetPropertyAsync("meta")).JsonValueAsync<JsonElement>();
        try
        {
            return (json.Deserialize<StepMeta>(Json) ?? StepMeta.None, result);
        }
        catch (JsonException)
        {
            // The page has tampered with what the script uses.
            return (StepMeta.None, result);
        }
    }

    private static string SignatureOf(StepMeta meta) =>
        string.Join('\n', meta.Fields.Select(f => $"{f.Kind}|{f.Name}|{f.Label}|{f.Required}").Append($"{meta.End}|{meta.HandOff}"));

    /// <summary>Only the two hand-offs a page can show; anything else the script returns is ignored.</summary>
    private static ApplyReason? HandOffOf(StepMeta meta) => meta.HandOff switch
    {
        "Captcha" => ApplyReason.Captcha,
        "LoginWall" => ApplyReason.LoginWall,
        _ => null,
    };

    private static FormField ToField(string id, string key, FieldMeta meta)
    {
        var label = FormText.Clean(meta.Label, ApplyFieldResult.LabelMaxLength);
        List<string> groups = [.. (meta.Groups ?? []).Select(g => FormText.Clean(g, ApplyFieldResult.LabelMaxLength))];

        // The boards label a file input "Attach"; what it is for is the name of the group it is alone in.
        if (meta.Kind == FormFieldKind.File && meta.FileGroup is { } fileGroup && FileButtonLabels.Contains(FormText.LabelKey(label)))
        {
            label = FormText.Clean(fileGroup, ApplyFieldResult.LabelMaxLength);
        }

        // F0.3-AC2: a field the page gives no name at all is still recorded under something a person can read.
        if (string.IsNullOrWhiteSpace(label))
        {
            label = FormText.NoLabel;
        }

        return new FormField(
            id,
            key,
            meta.Kind,
            label,
            meta.IsNamed,
            groups,
            meta.Required,
            (meta.InputType ?? string.Empty).ToLowerInvariant(),
            meta.Autocomplete ?? string.Empty,
            meta.MaxLength,
            string.IsNullOrEmpty(meta.Pattern) ? null : meta.Pattern,
            meta.Accept ?? string.Empty,

            // A list that had to be cut cannot show that an option is the only match.
            meta.Options is null || meta.Options.Count > MaxOptions
                ? []
                : [.. meta.Options.Select(o => FormText.Clean(o, MaxOptionLength))],
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(meta.State ?? string.Empty))));
    }

    private sealed record StepMeta(bool Found, FormStepEnd End, IReadOnlyList<FieldMeta> Fields, string? HandOff)
    {
        public static StepMeta None { get; } = new(false, FormStepEnd.None, [], null);

        public IReadOnlyList<FieldMeta> Fields { get; } = Fields ?? [];
    }

    private sealed record FieldMeta(
        FormFieldKind Kind,
        string? Label,
        bool IsNamed,
        string? FileGroup,
        IReadOnlyList<string>? Groups,
        bool Required,
        string? InputType,
        string? Autocomplete,
        int? MaxLength,
        string? Pattern,
        string? Accept,
        string? Name,
        IReadOnlyList<string>? Options,
        string? State);
}
