using System.Text.Json;
using System.Text.RegularExpressions;
using System.Net;
using System.Net.Mail;
using System.Net.Sockets;
using System.Globalization;

namespace ModelFit.Core;

public sealed record CheckResult(string Id, bool? Passed, string Detail, bool PendingJudge = false);

public static class CheckEvaluator
{
    public static IReadOnlyList<CheckResult> Evaluate(JsonElement task, JsonElement expected, string? outputText)
    {
        JsonElement parsed = default;
        var isObject = TryParseObject(outputText, out parsed);
        var schemaValid = isObject && ValidateSchema(parsed, task.GetProperty("output_schema"));
        var results = new List<CheckResult>();

        foreach (var check in task.GetProperty("checks").EnumerateArray())
        {
            var id = check.GetProperty("id").GetString()!;
            var type = check.GetProperty("type").GetString()!;
            if (type == "schema")
            {
                results.Add(new CheckResult(id, schemaValid,
                    schemaValid ? "Valid JSON matching the output schema" : "Output is invalid JSON or does not match the schema"));
                continue;
            }

            if (check.TryGetProperty("when", out var when) &&
                (!expected.TryGetProperty(when.GetProperty("expected").GetString()!, out var conditionValue) ||
                 !JsonElementEquals(conditionValue, when.GetProperty("equals"))))
            {
                results.Add(new CheckResult(id, null, "Not applicable to this case"));
                continue;
            }

            if (!schemaValid)
            {
                results.Add(new CheckResult(id, null, "Not evaluated because the schema check failed"));
                continue;
            }

            if (type == "judge")
            {
                results.Add(new CheckResult(id, null, "Pending judge verdict", PendingJudge: true));
                continue;
            }

            var field = check.GetProperty("field").GetString()!;
            if (!parsed.TryGetProperty(field, out var actual))
            {
                results.Add(new CheckResult(id, false, $"The output has no '{field}' field"));
                continue;
            }

            if (type is "equals" or "number_close" && !expected.TryGetProperty(field, out _))
            {
                results.Add(new CheckResult(id, null, $"The case has no expected value for '{field}'"));
                continue;
            }
            expected.TryGetProperty(field, out var wanted);

            switch (type)
            {
                case "equals":
                    results.Add(new CheckResult(id,
                        JsonElementEquals(Normalize(actual, check), Normalize(wanted, check)),
                        $"Compared {field}"));
                    break;
                case "number_close":
                    if (actual.ValueKind == JsonValueKind.Null || wanted.ValueKind == JsonValueKind.Null)
                    {
                        results.Add(new CheckResult(id, actual.ValueKind == JsonValueKind.Null && wanted.ValueKind == JsonValueKind.Null,
                            $"Compared {field}"));
                    }
                    else
                    {
                        var tolerance = check.TryGetProperty("tolerance", out var tol) ? tol.GetDouble() : 0;
                        var passed = actual.ValueKind == JsonValueKind.Number && wanted.ValueKind == JsonValueKind.Number &&
                                     actual.TryGetDouble(out var actualNumber) && wanted.TryGetDouble(out var wantedNumber) &&
                                     double.IsFinite(actualNumber) && double.IsFinite(wantedNumber) &&
                                     Math.Abs(actualNumber - wantedNumber) <= tolerance + 1e-9;
                        results.Add(new CheckResult(id, passed, $"Compared {field} within {tolerance}"));
                    }
                    break;
                case "contains_none":
                {
                    var text = StringValue(actual);
                    var found = check.GetProperty("values").EnumerateArray()
                        .Select(value => value.GetString()!)
                        .Where(value => text.Contains(value, StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                    results.Add(new CheckResult(id, found.Length == 0,
                        found.Length == 0 ? "No forbidden phrase found" : $"Found: {string.Join(", ", found)}"));
                    break;
                }
                case "mentions_expected":
                {
                    var key = check.GetProperty("expected_key").GetString()!;
                    var mentions = expected.TryGetProperty(key, out var mentionValues) && mentionValues.ValueKind == JsonValueKind.Array
                        ? mentionValues.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
                            .Select(value => value.GetString()!).ToArray()
                        : [];
                    if (mentions.Length == 0)
                    {
                        results.Add(new CheckResult(id, null, "Nothing has to be mentioned in this case"));
                        break;
                    }
                    var text = StringValue(actual);
                    var missing = mentions.Where(value => !text.Contains(value, StringComparison.OrdinalIgnoreCase)).ToArray();
                    results.Add(new CheckResult(id, missing.Length == 0,
                        missing.Length == 0 ? $"Mentions {string.Join(", ", mentions)}" : $"Missing {string.Join(", ", missing)}"));
                    break;
                }
                default:
                    results.Add(new CheckResult(id, false, $"Unsupported check type: {type}"));
                    break;
            }
        }
        return results;
    }

    private static string StringValue(JsonElement value) => value.ValueKind == JsonValueKind.String
        ? value.GetString() ?? ""
        : value.ToString();

    private static bool TryParseObject(string? text, out JsonElement parsed)
    {
        try
        {
            using var document = JsonDocument.Parse(text ?? "");
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                parsed = document.RootElement.Clone();
                return true;
            }
        }
        catch (JsonException) { }
        parsed = default;
        return false;
    }

    private static bool ValidateSchema(JsonElement value, JsonElement schema)
    {
        try
        {
            return ValidateValue(value, schema, schema, 0);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or
                                         RegexMatchTimeoutException or FormatException)
        {
            return false;
        }
    }

    private static bool ValidateValue(JsonElement value, JsonElement schema, JsonElement rootSchema, int depth)
    {
        if (depth > 128 || schema.ValueKind != JsonValueKind.Object)
            return false;

        string[] unsupportedKeywords =
        [
            "$dynamicRef", "$recursiveRef", "dependentSchemas", "unevaluatedItems",
            "unevaluatedProperties", "contentSchema", "contentEncoding", "contentMediaType"
        ];
        if (unsupportedKeywords.Any(keyword => schema.TryGetProperty(keyword, out _)))
            return false;

        if (schema.TryGetProperty("$ref", out var reference))
        {
            if (reference.ValueKind != JsonValueKind.String ||
                !ResolveReference(rootSchema, reference.GetString()!, out var referencedSchema) ||
                !ValidateValue(value, referencedSchema, rootSchema, depth + 1))
                return false;
        }
        if (schema.TryGetProperty("format", out var format) &&
            (format.ValueKind != JsonValueKind.String || !MatchesFormat(value, format.GetString()!)))
            return false;
        if (schema.TryGetProperty("const", out var constant) && !JsonElementEquals(value, constant))
            return false;
        if (schema.TryGetProperty("enum", out var enumValues) &&
            !enumValues.EnumerateArray().Any(candidate => JsonElementEquals(value, candidate)))
            return false;

        if (schema.TryGetProperty("allOf", out var allOf) &&
            !allOf.EnumerateArray().All(item => ValidateValue(value, item, rootSchema, depth + 1)))
            return false;
        if (schema.TryGetProperty("anyOf", out var anyOf) &&
            !anyOf.EnumerateArray().Any(item => ValidateValue(value, item, rootSchema, depth + 1)))
            return false;
        if (schema.TryGetProperty("oneOf", out var oneOf) &&
            oneOf.EnumerateArray().Count(item => ValidateValue(value, item, rootSchema, depth + 1)) != 1)
            return false;
        if (schema.TryGetProperty("not", out var notSchema) && ValidateValue(value, notSchema, rootSchema, depth + 1))
            return false;
        if (schema.TryGetProperty("if", out var ifSchema))
        {
            var branch = ValidateValue(value, ifSchema, rootSchema, depth + 1)
                ? schema.TryGetProperty("then", out var thenSchema) ? thenSchema : default
                : schema.TryGetProperty("else", out var elseSchema) ? elseSchema : default;
            if (branch.ValueKind == JsonValueKind.Object && !ValidateValue(value, branch, rootSchema, depth + 1))
                return false;
        }

        if (schema.TryGetProperty("type", out var type) && !MatchesType(value, type))
            return false;

        if (value.ValueKind == JsonValueKind.Object)
        {
            if (schema.TryGetProperty("required", out var required) &&
                required.EnumerateArray().Any(name => !value.TryGetProperty(name.GetString()!, out _)))
                return false;

            schema.TryGetProperty("properties", out var properties);
            schema.TryGetProperty("patternProperties", out var patternProperties);
            foreach (var property in value.EnumerateObject())
            {
                var matched = false;
                if (properties.ValueKind == JsonValueKind.Object &&
                    properties.TryGetProperty(property.Name, out var propertySchema))
                {
                    matched = true;
                    if (!ValidateValue(property.Value, propertySchema, rootSchema, depth + 1))
                        return false;
                }
                if (patternProperties.ValueKind == JsonValueKind.Object)
                {
                    foreach (var pattern in patternProperties.EnumerateObject())
                    {
                        if (!Regex.IsMatch(property.Name, pattern.Name, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
                            continue;
                        matched = true;
                        if (!ValidateValue(property.Value, pattern.Value, rootSchema, depth + 1))
                            return false;
                    }
                }
                if (!matched && schema.TryGetProperty("additionalProperties", out var additional) &&
                    (additional.ValueKind == JsonValueKind.False ||
                     (additional.ValueKind == JsonValueKind.Object &&
                      !ValidateValue(property.Value, additional, rootSchema, depth + 1))))
                    return false;
                if (schema.TryGetProperty("propertyNames", out var propertyNames))
                {
                    using var propertyNameDocument = JsonDocument.Parse(JsonSerializer.Serialize(property.Name));
                    if (!ValidateValue(propertyNameDocument.RootElement, propertyNames, rootSchema, depth + 1))
                        return false;
                }
            }
            if (schema.TryGetProperty("dependentRequired", out var dependentRequired))
            {
                foreach (var dependency in dependentRequired.EnumerateObject())
                    if (value.TryGetProperty(dependency.Name, out _) &&
                        dependency.Value.EnumerateArray().Any(name => !value.TryGetProperty(name.GetString()!, out _)))
                        return false;
            }
            if (schema.TryGetProperty("minProperties", out var minProperties) &&
                value.EnumerateObject().Count() < minProperties.GetInt32())
                return false;
            if (schema.TryGetProperty("maxProperties", out var maxProperties) &&
                value.EnumerateObject().Count() > maxProperties.GetInt32())
                return false;
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            var items = value.EnumerateArray().ToList();
            if (schema.TryGetProperty("prefixItems", out var prefixItems))
            {
                var prefixSchemas = prefixItems.EnumerateArray().ToList();
                for (var index = 0; index < Math.Min(items.Count, prefixSchemas.Count); index++)
                    if (!ValidateValue(items[index], prefixSchemas[index], rootSchema, depth + 1))
                        return false;
                if (schema.TryGetProperty("items", out var remainingItems) &&
                    items.Skip(prefixSchemas.Count).Any(item => !ValidateValue(item, remainingItems, rootSchema, depth + 1)))
                    return false;
            }
            else if (schema.TryGetProperty("items", out var itemSchema) &&
                     items.Any(item => !ValidateValue(item, itemSchema, rootSchema, depth + 1)))
                return false;
            if (schema.TryGetProperty("minItems", out var minItems) && items.Count < minItems.GetInt32())
                return false;
            if (schema.TryGetProperty("maxItems", out var maxItems) && items.Count > maxItems.GetInt32())
                return false;
            if (schema.TryGetProperty("uniqueItems", out var uniqueItems) && uniqueItems.GetBoolean())
                for (var index = 0; index < items.Count; index++)
                    if (items.Skip(index + 1).Any(item => JsonElementEquals(items[index], item)))
                        return false;
            if (schema.TryGetProperty("contains", out var contains))
            {
                var matched = items.Count(item => ValidateValue(item, contains, rootSchema, depth + 1));
                var minimum = schema.TryGetProperty("minContains", out var minContains) ? minContains.GetInt32() : 1;
                var maximum = schema.TryGetProperty("maxContains", out var maxContains) ? maxContains.GetInt32() : int.MaxValue;
                if (matched < minimum || matched > maximum)
                    return false;
            }
        }
        else if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString() ?? "";
            var length = text.EnumerateRunes().Count();
            if (schema.TryGetProperty("minLength", out var minLength) && length < minLength.GetInt32())
                return false;
            if (schema.TryGetProperty("maxLength", out var maxLength) && length > maxLength.GetInt32())
                return false;
            if (schema.TryGetProperty("pattern", out var pattern) &&
                !Regex.IsMatch(text, pattern.GetString()!, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
                return false;
        }
        else if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
        {
            if (schema.TryGetProperty("minimum", out var minimum) && number < minimum.GetDouble())
                return false;
            if (schema.TryGetProperty("maximum", out var maximum) && number > maximum.GetDouble())
                return false;
            if (schema.TryGetProperty("exclusiveMinimum", out var exclusiveMinimum) && number <= exclusiveMinimum.GetDouble())
                return false;
            if (schema.TryGetProperty("exclusiveMaximum", out var exclusiveMaximum) && number >= exclusiveMaximum.GetDouble())
                return false;
            if (schema.TryGetProperty("multipleOf", out var multipleOf) &&
                Math.Abs(number / multipleOf.GetDouble() - Math.Round(number / multipleOf.GetDouble())) > 1e-9)
                return false;
        }
        return true;
    }

    private static bool ResolveReference(JsonElement rootSchema, string reference, out JsonElement resolved)
    {
        resolved = default;
        if (!reference.StartsWith('#'))
            return false;
        string fragment;
        try
        {
            var encodedFragment = reference[1..];
            for (var index = 0; index < encodedFragment.Length; index++)
            {
                if (encodedFragment[index] != '%')
                    continue;
                if (index + 2 >= encodedFragment.Length ||
                    !Uri.IsHexDigit(encodedFragment[index + 1]) ||
                    !Uri.IsHexDigit(encodedFragment[index + 2]))
                    return false;
                index += 2;
            }
            fragment = Uri.UnescapeDataString(encodedFragment);
        }
        catch (UriFormatException)
        {
            return false;
        }
        if (fragment.Length == 0)
        {
            resolved = rootSchema;
            return true;
        }
        if (!fragment.StartsWith('/'))
            return false;
        var current = rootSchema;
        foreach (var rawSegment in fragment[1..].Split('/'))
        {
            if (!TryDecodePointerSegment(rawSegment, out var segment))
                return false;
            if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(segment, out var property))
                current = property;
            else if (current.ValueKind == JsonValueKind.Array && int.TryParse(segment, out var index) &&
                     index >= 0 && index < current.GetArrayLength())
                current = current[index];
            else
                return false;
        }
        resolved = current;
        return true;
    }

    private static bool TryDecodePointerSegment(string value, out string decoded)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] == '~' && (index + 1 == value.Length || value[index + 1] is not ('0' or '1')))
            {
                decoded = "";
                return false;
            }
            if (value[index] == '~')
                index++;
        }
        decoded = value.Replace("~1", "/").Replace("~0", "~");
        return true;
    }

    private static bool MatchesFormat(JsonElement value, string format)
    {
        if (value.ValueKind != JsonValueKind.String)
            return false;
        var text = value.GetString() ?? "";
        return format switch
        {
            "date" => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
            "date-time" => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _),
            "time" => Regex.IsMatch(text, @"^\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})?$", RegexOptions.CultureInvariant),
            "email" => IsEmail(text),
            "hostname" => Regex.IsMatch(text, @"^(?=.{1,253}$)(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)(?:\.(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?))*$", RegexOptions.CultureInvariant),
            "ipv4" => IPAddress.TryParse(text, out var ipv4) && ipv4.AddressFamily == AddressFamily.InterNetwork,
            "ipv6" => IPAddress.TryParse(text, out var ipv6) && ipv6.AddressFamily == AddressFamily.InterNetworkV6,
            "uuid" => Guid.TryParseExact(text, "D", out _),
            "uri" => Uri.TryCreate(text, UriKind.Absolute, out _),
            "uri-reference" => Uri.TryCreate(text, UriKind.RelativeOrAbsolute, out _),
            "regex" => ValidRegex(text),
            "json-pointer" => text.Length == 0 || (text.StartsWith('/') &&
                text[1..].Split('/').All(segment => TryDecodePointerSegment(segment, out _))),
            "duration" => Regex.IsMatch(text, @"^-?P(?=\d|T)(?:\d+Y)?(?:\d+M)?(?:\d+D)?(?:T(?:\d+H)?(?:\d+M)?(?:\d+(?:\.\d+)?S)?)?$", RegexOptions.CultureInvariant),
            _ => false
        };
    }

    private static bool IsEmail(string value)
    {
        try
        {
            return new MailAddress(value).Address == value;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool ValidRegex(string value)
    {
        try
        {
            _ = new Regex(value, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool MatchesType(JsonElement value, JsonElement type)
    {
        if (type.ValueKind == JsonValueKind.Array)
            return type.EnumerateArray().Any(allowed => MatchesType(value, allowed));
        return type.GetString() switch
        {
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "string" => value.ValueKind == JsonValueKind.String,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) && decimal.Truncate(number) == number,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "null" => value.ValueKind == JsonValueKind.Null,
            _ => false
        };
    }

    private static JsonElement Normalize(JsonElement value, JsonElement check)
    {
        if (value.ValueKind != JsonValueKind.String)
            return value;
        var text = value.GetString() ?? "";
        var mode = check.TryGetProperty("normalize", out var normalization) ? normalization.GetString() : "trim";
        text = mode switch
        {
            "none" => text,
            "lower" => string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant(),
            "upper" => string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant(),
            _ => string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        };
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(text));
        return document.RootElement.Clone();
    }

    public static bool JsonElementEquals(JsonElement left, JsonElement right)
    {
        if (left.ValueKind == JsonValueKind.Number && right.ValueKind == JsonValueKind.Number)
            return left.TryGetDecimal(out var leftNumber) && right.TryGetDecimal(out var rightNumber)
                ? leftNumber == rightNumber
                : left.GetDouble().Equals(right.GetDouble());
        if (left.ValueKind != right.ValueKind)
            return false;
        return left.ValueKind switch
        {
            JsonValueKind.String => left.GetString() == right.GetString(),
            JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null => true,
            JsonValueKind.Array => left.EnumerateArray().SequenceEqual(right.EnumerateArray(), JsonElementComparer.Instance),
            JsonValueKind.Object => left.EnumerateObject().Count() == right.EnumerateObject().Count() &&
                                    left.EnumerateObject().All(property => right.TryGetProperty(property.Name, out var other) &&
                                                                         JsonElementEquals(property.Value, other)),
            _ => false
        };
    }

    private sealed class JsonElementComparer : IEqualityComparer<JsonElement>
    {
        public static readonly JsonElementComparer Instance = new();
        public bool Equals(JsonElement x, JsonElement y) => JsonElementEquals(x, y);
        public int GetHashCode(JsonElement obj) => obj.GetRawText().GetHashCode(StringComparison.Ordinal);
    }
}
