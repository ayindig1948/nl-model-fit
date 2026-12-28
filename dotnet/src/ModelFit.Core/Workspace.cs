using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Encodings.Web;

namespace ModelFit.Core;

public sealed class Workspace
{
    public Workspace(string root) => Root = Path.GetFullPath(root);

    public string Root { get; }

    public JsonElement LoadJson(string relativePath)
    {
        var path = Path.Combine(Root, relativePath);
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.Clone();
    }

    public JsonElement LoadRunManifest(string runId)
    {
        return LoadJson(Path.Combine("runs", runId, "manifest.json").Replace('\\', '/'));
    }

    public JsonElement LoadTask() => LoadJson("task.json");

    public IReadOnlyList<JsonElement> LoadCases()
    {
        var path = Path.Combine(Root, "cases.jsonl");
        return File.ReadLines(path)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line =>
            {
                using var document = JsonDocument.Parse(line);
                return WorkspaceCanonicalizer.NormalizeCase(document.RootElement, excludeNotes: true);
            }).ToList();
    }

    public IReadOnlyList<JsonElement> LoadLabels()
    {
        var path = Path.Combine(Root, "labels.json");
        if (!File.Exists(path))
            return [];
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.GetProperty("labels").EnumerateArray()
            .Select(label => label.Clone()).ToList();
    }

    public IEnumerable<JsonElement> LoadCalls(string runId)
    {
        var path = Path.Combine(Root, "runs", runId, "calls.jsonl");
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            using var document = JsonDocument.Parse(line);
            yield return document.RootElement.Clone();
        }
    }

    public string LatestRunId()
    {
        var runs = Path.Combine(Root, "runs");
        if (!Directory.Exists(runs))
            throw new InvalidOperationException("This workspace has no runs.");

        var latest = Directory.GetDirectories(runs)
            .Select(directory =>
            {
                var manifestPath = Path.Combine(directory, "manifest.json");
                if (!File.Exists(manifestPath))
                    return (Directory: directory, CreatedAt: DateTimeOffset.MinValue);
                try
                {
                    using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
                    var created = manifest.RootElement.GetProperty("created_at").GetString();
                    return (Directory: directory,
                        CreatedAt: DateTimeOffset.TryParse(created, out var value) ? value : DateTimeOffset.MinValue);
                }
                catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
                {
                    return (Directory: directory, CreatedAt: DateTimeOffset.MinValue);
                }
            })
            .Where(item => item.CreatedAt != DateTimeOffset.MinValue)
            .OrderByDescending(item => item.CreatedAt)
            .Select(item => item.Directory)
            .FirstOrDefault();
        if (latest is null)
            throw new InvalidOperationException("This workspace has no runs.");
        return Path.GetFileName(latest);
    }
}

public static class WorkspaceCanonicalizer
{
    public static JsonElement NormalizeTask(JsonElement task)
    {
        var normalized = new JsonObject
        {
            ["name"] = Node(task, "name"),
            ["description"] = Node(task, "description") ?? JsonValue.Create(""),
            ["prompt"] = Node(task, "prompt"),
            ["output_schema"] = Node(task, "output_schema"),
            ["checks"] = new JsonArray(task.GetProperty("checks").EnumerateArray()
                .Select(NormalizeCheck).ToArray()),
            ["gate"] = NormalizeGate(task.TryGetProperty("gate", out var gate) ? gate : default),
            ["baseline_model"] = Node(task, "baseline_model"),
            ["blocked_passes_when"] = Node(task, "blocked_passes_when")
        };
        return ToElement(normalized);
    }

    public static JsonElement NormalizeCase(JsonElement value, bool excludeNotes)
    {
        var normalized = new JsonObject
        {
            ["id"] = Node(value, "id"),
            ["input"] = Node(value, "input"),
            ["expected"] = Node(value, "expected"),
            ["tags"] = Node(value, "tags") ?? new JsonArray()
        };
        if (!excludeNotes)
            normalized["notes"] = Node(value, "notes");
        normalized["facts"] = Node(value, "facts");
        return ToElement(normalized);
    }

    public static string DatasetHash(IReadOnlyList<JsonElement> cases) =>
        CanonicalJson.Hash(new JsonArray(cases.Select(item => JsonNode.Parse(item.GetRawText())).ToArray()));

    private static JsonObject NormalizeCheck(JsonElement check) => new()
    {
        ["id"] = Node(check, "id"),
        ["type"] = Node(check, "type"),
        ["label"] = Node(check, "label"),
        ["field"] = Node(check, "field"),
        ["normalize"] = Node(check, "normalize") ?? JsonValue.Create("trim"),
        ["tolerance"] = FloatNode(check, "tolerance", 0.0),
        ["values"] = Node(check, "values") ?? new JsonArray(),
        ["expected_key"] = Node(check, "expected_key"),
        ["when"] = Node(check, "when"),
        ["rubric"] = Node(check, "rubric")
    };

    private static JsonObject NormalizeGate(JsonElement gate)
    {
        return new JsonObject
        {
            ["repetitions"] = Node(gate, "repetitions") ?? JsonValue.Create(3),
            ["min_pass_rate"] = FloatNode(gate, "min_pass_rate", 0.9),
            ["max_critical_failures"] = Node(gate, "max_critical_failures") ?? JsonValue.Create(0),
            ["min_consistency"] = FloatNode(gate, "min_consistency", 0.9),
            ["max_error_rate"] = FloatNode(gate, "max_error_rate", 0.02),
            ["max_p95_latency_ms"] = Node(gate, "max_p95_latency_ms"),
            ["critical_tag"] = Node(gate, "critical_tag") ?? JsonValue.Create("critical"),
            ["judge_min_labels"] = Node(gate, "judge_min_labels") ?? JsonValue.Create(10),
            ["judge_min_agreement"] = FloatNode(gate, "judge_min_agreement", 0.8)
        };
    }

    private static JsonNode? Node(JsonElement value, string property) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var child)
            ? JsonNode.Parse(child.GetRawText())
            : null;

    private static JsonNode FloatNode(JsonElement value, string property, double fallback)
    {
        var number = value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var child) &&
                     child.ValueKind == JsonValueKind.Number
            ? child.GetDouble()
            : fallback;
        var text = number.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        if (!text.Contains('.') && !text.Contains('E') && !text.Contains('e'))
            text += ".0";
        return JsonNode.Parse(text)!;
    }

    private static JsonElement ToElement(JsonNode value)
    {
        using var document = JsonDocument.Parse(value.ToJsonString());
        return document.RootElement.Clone();
    }
}

public static class CanonicalJson
{
    public static string Hash(JsonElement value)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
               {
                   Indented = false,
                   Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
               }))
            WriteCanonical(writer, value);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream.ToArray())).ToLowerInvariant();
    }

    public static string Hash(JsonNode value)
    {
        using var document = JsonDocument.Parse(value.ToJsonString());
        return Hash(document.RootElement);
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                    WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.Number:
                writer.WriteRawValue(CanonicalNumber(value.GetRawText()));
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    private static string CanonicalNumber(string raw)
    {
        if (!raw.Contains('.') && !raw.Contains('e') && !raw.Contains('E'))
            return raw;
        if (!double.TryParse(raw, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
            return raw;

        var text = number.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        var exponentIndex = text.IndexOfAny(['E', 'e']);
        if (exponentIndex < 0)
            return text.Contains('.') ? text : text + ".0";

        var mantissa = text[..exponentIndex];
        var exponent = int.Parse(text[(exponentIndex + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        return $"{mantissa}e{(exponent >= 0 ? "+" : "-")}{Math.Abs(exponent):D2}";
    }
}
