using Microsoft.Kiota.Abstractions;
using Microsoft.Kiota.Http.HttpClientLibrary;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AIOrchestrator.API;

internal static partial class ClickUpRequestExecutor
{
    private const int MaximumResultCharacters = 60_000;
    private const int MaximumErrorCharacters = 8_000;

    internal static string? Validate(JsonElement arguments, OperationContract contract)
    {
        var inputProperties = contract.InputSchema["properties"] as JsonObject ?? new JsonObject();
        var supplied = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in arguments.EnumerateObject())
        {
            if (!supplied.TryAdd(property.Name, property.Value))
                return $"argument '{property.Name}' appears more than once with different casing.";
        }

        var unknown = supplied.Keys.Where(x => !inputProperties.ContainsKey(x)).ToArray();
        if (unknown.Length > 0)
            return $"unknown argument(s): {string.Join(", ", unknown)}. Valid arguments: {string.Join(", ", inputProperties.Select(x => x.Key))}.";

        if (contract.InputSchema["required"] is JsonArray required)
        {
            var missing = required.OfType<JsonValue>()
                .Select(node => node.TryGetValue<string>(out var name) ? name : null)
                .Where(name => name is not null)
                .Where(name => !supplied.ContainsKey(name!))
                .ToArray();
            if (missing.Length > 0)
                return $"missing required argument(s): {string.Join(", ", missing!)}.";
        }

        var errors = new List<string>();
        foreach (var pair in supplied)
        {
            if (inputProperties[pair.Key] is { } schema)
                ValidateValue(pair.Value, schema, pair.Key, errors);
            if (errors.Count >= 5) break;
        }
        return errors.Count == 0 ? null : string.Join(" ", errors);
    }

    /// <summary>Rewrites numeric strings into JSON numbers where the operation schema declares a number or integer.
    /// ClickUp returns identifiers as strings while its published schemas type them as numbers, so a value copied
    /// from one operation's result must be accepted by the next operation's request.</summary>
    internal static JsonElement Normalize(JsonElement arguments, OperationContract contract)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            return arguments;
        var properties = contract.InputSchema["properties"] as JsonObject;
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in arguments.EnumerateObject())
            {
                writer.WritePropertyName(property.Name);
                WriteNormalized(writer, property.Value, properties?[property.Name] as JsonObject);
            }
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    private static void WriteNormalized(Utf8JsonWriter writer, JsonElement value, JsonObject? schema)
    {
        if (schema is not null && value.ValueKind == JsonValueKind.String && NumericOnly(schema)
            && TryNumericJson(value.GetString(), !DeclaresType(schema, "number"), out var numeric))
        {
            writer.WriteRawValue(numeric, skipInputValidation: true);
            return;
        }
        if (schema is not null && value.ValueKind == JsonValueKind.Array && schema["items"] is JsonObject itemSchema)
        {
            writer.WriteStartArray();
            foreach (var item in value.EnumerateArray())
                WriteNormalized(writer, item, itemSchema);
            writer.WriteEndArray();
            return;
        }
        value.WriteTo(writer);
    }

    /// <summary>Declared as a number/integer and never as a string, so rewriting the value cannot change its meaning.</summary>
    private static bool NumericOnly(JsonObject schema)
        => (DeclaresType(schema, "number") || DeclaresType(schema, "integer"))
            && !DeclaresType(schema, "string");

    private static bool DeclaresType(JsonObject schema, string type)
    {
        if (GetDeclaredTypes(schema).Contains(type, StringComparer.Ordinal))
            return true;
        foreach (var keyword in new[] { "oneOf", "anyOf", "allOf" })
            if (schema[keyword] is JsonArray branches
                && branches.OfType<JsonObject>().Any(branch => GetDeclaredTypes(branch).Contains(type, StringComparer.Ordinal)))
                return true;
        return false;
    }

    private static bool TryNumericJson(string? text, bool integerOnly, out string numeric)
    {
        numeric = "";
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var trimmed = text.Trim();
        if (integerOnly)
        {
            if (!long.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
                return false;
            numeric = integer.ToString(CultureInfo.InvariantCulture);
            return true;
        }
        if (!decimal.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            return false;
        numeric = number.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    internal static async Task<string> ExecuteAsync(
        ClickUpOperationDescriptor operation,
        OperationContract contract,
        JsonElement arguments,
        HttpClientRequestAdapter requestAdapter,
        HttpClient httpClient,
        Func<string, string> resolveFilePath,
        CancellationToken cancellationToken = default)
    {
        var supplied = arguments.EnumerateObject()
            .ToDictionary(x => x.Name, x => x.Value.Clone(), StringComparer.OrdinalIgnoreCase);
        var url = BuildUrl(operation, supplied);
        var method = ToKiotaMethod(operation.Method);
        var requestInformation = new RequestInformation(method, "{+baseurl}", new Dictionary<string, object>
        {
            ["baseurl"] = url
        })
        {
            URI = new Uri(url, UriKind.Absolute)
        };
        requestInformation.Headers.TryAdd("Accept", "application/json");

        using var request = await requestAdapter
            .ConvertToNativeRequestAsync<HttpRequestMessage>(requestInformation, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("The ClickUp request could not be created.");
        request.Content = BuildContent(operation, contract, supplied, resolveFilePath);

        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return FormatFailure(operation, response, responseBody);
        return FormatSuccess(response, responseBody);
    }

    private static string BuildUrl(ClickUpOperationDescriptor operation, IReadOnlyDictionary<string, JsonElement> arguments)
    {
        var path = operation.Path;
        foreach (var parameter in operation.Parameters.Where(x => x.Location == "path"))
        {
            if (!arguments.TryGetValue(parameter.Name, out var value))
                continue;
            var replacement = Uri.EscapeDataString(ToScalar(value));
            path = Regex.Replace(path, "\\{" + Regex.Escape(parameter.Name) + "\\}", replacement, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        if (PathPlaceholder().IsMatch(path))
            throw new InvalidOperationException("One or more required resource identifiers are missing.");

        var query = new List<KeyValuePair<string, string>>();
        foreach (var parameter in operation.Parameters.Where(x => x.Location == "query"))
        {
            if (!arguments.TryGetValue(parameter.Name, out var value) || value.ValueKind == JsonValueKind.Null)
                continue;
            AddQueryValues(query, parameter, value);
        }

        var url = operation.BaseUrl + (path.StartsWith('/') ? path : "/" + path);
        if (query.Count > 0)
            url += "?" + string.Join("&", query.Select(x => $"{Uri.EscapeDataString(x.Key)}={Uri.EscapeDataString(x.Value)}"));
        return url;
    }

    private static void AddQueryValues(List<KeyValuePair<string, string>> output, ClickUpParameterDescriptor parameter, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            var values = value.EnumerateArray().Select(ToScalar).ToArray();
            var explode = parameter.Explode ?? parameter.Style.Equals("form", StringComparison.OrdinalIgnoreCase);
            if (explode)
                output.AddRange(values.Select(x => new KeyValuePair<string, string>(parameter.Name, x)));
            else if (values.Length > 0)
                output.Add(new KeyValuePair<string, string>(parameter.Name, string.Join(',', values)));
            return;
        }

        if (value.ValueKind == JsonValueKind.Object && parameter.Style.Equals("deepObject", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var property in value.EnumerateObject())
                output.Add(new KeyValuePair<string, string>($"{parameter.Name}[{property.Name}]", ToScalar(property.Value)));
            return;
        }
        output.Add(new KeyValuePair<string, string>(parameter.Name, ToScalar(value)));
    }

    private static HttpContent? BuildContent(
        ClickUpOperationDescriptor operation,
        OperationContract contract,
        IReadOnlyDictionary<string, JsonElement> arguments,
        Func<string, string> resolveFilePath)
    {
        if (operation.RequestBody is null)
            return null;
        if (contract.IsMultipart)
            return BuildMultipart(operation, contract, arguments, resolveFilePath);

        JsonElement? body = null;
        if (contract.BodyIsNested)
        {
            if (arguments.TryGetValue("body", out var nested)) body = nested;
        }
        else
        {
            var present = contract.BodyPropertyNames.Where(arguments.ContainsKey).ToArray();
            if (present.Length > 0 || operation.RequestBody.Required)
            {
                using var stream = new MemoryStream();
                using (var writer = new Utf8JsonWriter(stream))
                {
                    writer.WriteStartObject();
                    foreach (var name in present)
                    {
                        writer.WritePropertyName(name);
                        arguments[name].WriteTo(writer);
                    }
                    writer.WriteEndObject();
                }
                using var document = JsonDocument.Parse(stream.ToArray());
                body = document.RootElement.Clone();
            }
        }
        if (body is null)
            return null;

        if (operation.RequestBody.ContentType.Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase)
            && body.Value.ValueKind == JsonValueKind.Object)
        {
            return new FormUrlEncodedContent(body.Value.EnumerateObject()
                .Select(x => new KeyValuePair<string, string>(x.Name, ToScalar(x.Value))));
        }
        return new StringContent(body.Value.GetRawText(), Encoding.UTF8, operation.RequestBody.ContentType);
    }

    private static MultipartFormDataContent BuildMultipart(
        ClickUpOperationDescriptor operation,
        OperationContract contract,
        IReadOnlyDictionary<string, JsonElement> arguments,
        Func<string, string> resolveFilePath)
    {
        var multipart = new MultipartFormDataContent();
        try
        {
            foreach (var name in contract.BodyPropertyNames)
            {
                if (arguments.TryGetValue(name, out var value) && value.ValueKind != JsonValueKind.Null)
                    multipart.Add(new StringContent(ToScalar(value), Encoding.UTF8), name);
            }

            var fieldName = contract.MultipartFileFieldName
                ?? (operation.ApiVersion == "v2" ? "attachment[]" : "attachment");
            if (operation.ApiVersion == "v2" && fieldName.Equals("attachment", StringComparison.OrdinalIgnoreCase))
                fieldName = "attachment[]";
            foreach (var pathValue in arguments["file_paths"].EnumerateArray())
            {
                var agentPath = pathValue.GetString();
                if (string.IsNullOrWhiteSpace(agentPath))
                    throw new FileNotFoundException("An upload path is empty.");
                var hostPath = resolveFilePath(agentPath);
                if (!File.Exists(hostPath))
                    throw new FileNotFoundException("An upload file does not exist.", hostPath);
                var fileContent = new StreamContent(File.OpenRead(hostPath));
                fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                multipart.Add(fileContent, fieldName, Path.GetFileName(hostPath));
            }
            return multipart;
        }
        catch
        {
            multipart.Dispose();
            throw;
        }
    }

    private static void ValidateValue(JsonElement value, JsonNode schema, string path, List<string> errors)
    {
        if (value.ValueKind == JsonValueKind.Null)
        {
            if (schema is JsonObject nullable && SchemaAllowsNull(nullable)) return;
            errors.Add($"'{path}' cannot be null.");
            return;
        }
        if (schema is not JsonObject obj) return;

        if (obj["allOf"] is JsonArray allOf)
            foreach (var part in allOf.Where(x => x is not null)) ValidateValue(value, part!, path, errors);
        if (obj["oneOf"] is JsonArray oneOf && !oneOf.Where(x => x is not null).Any(x => IsValid(value, x!)))
            errors.Add($"'{path}' does not match any allowed shape.");
        if (obj["anyOf"] is JsonArray anyOf && !anyOf.Where(x => x is not null).Any(x => IsValid(value, x!)))
            errors.Add($"'{path}' does not match any allowed type.");

        var types = GetDeclaredTypes(obj);
        var typeMatches = types.Count == 0 || types.Any(type => TypeMatches(value, type));
        if (!typeMatches)
        {
            var hint = value.ValueKind == JsonValueKind.String
                && (types.Contains("number", StringComparer.Ordinal) || types.Contains("integer", StringComparer.Ordinal))
                ? " Pass the numeric value without quotes."
                : "";
            errors.Add($"'{path}' must be {string.Join(" or ", types)}; received {value.ValueKind.ToString().ToLowerInvariant()}.{hint}");
            return;
        }

        if (obj["enum"] is JsonArray allowed && !allowed.Any(x => x is not null && JsonNode.DeepEquals(x, JsonNode.Parse(value.GetRawText()))))
            errors.Add($"'{path}' must be one of: {string.Join(", ", allowed.Select(x => x?.ToJsonString()))}.");

        if (value.ValueKind == JsonValueKind.String)
        {
            var length = value.GetString()?.Length ?? 0;
            if (TryGetInt(obj, "minLength", out var minLength) && length < minLength) errors.Add($"'{path}' must have at least {minLength} characters.");
            if (TryGetInt(obj, "maxLength", out var maxLength) && length > maxLength) errors.Add($"'{path}' must have at most {maxLength} characters.");
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            var length = value.GetArrayLength();
            if (TryGetInt(obj, "minItems", out var minItems) && length < minItems) errors.Add($"'{path}' must contain at least {minItems} item(s).");
            if (TryGetInt(obj, "maxItems", out var maxItems) && length > maxItems) errors.Add($"'{path}' must contain at most {maxItems} item(s).");
            if (obj["items"] is { } itemSchema)
            {
                var index = 0;
                foreach (var item in value.EnumerateArray()) ValidateValue(item, itemSchema, $"{path}[{index++}]", errors);
            }
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            var supplied = value.EnumerateObject().ToDictionary(x => x.Name, x => x.Value, StringComparer.OrdinalIgnoreCase);
            if (obj["required"] is JsonArray objectRequired)
            {
                foreach (var requiredNode in objectRequired)
                {
                    if (requiredNode is JsonValue requiredValue
                        && requiredValue.TryGetValue<string>(out var requiredName)
                        && !supplied.ContainsKey(requiredName))
                        errors.Add($"'{path}.{requiredName}' is required.");
                }
            }
            if (obj["properties"] is JsonObject objectProperties)
                foreach (var pair in supplied)
                    if (objectProperties[pair.Key] is { } propertySchema) ValidateValue(pair.Value, propertySchema, $"{path}.{pair.Key}", errors);
        }
    }

    private static bool IsValid(JsonElement value, JsonNode schema)
    {
        var errors = new List<string>();
        ValidateValue(value, schema, "value", errors);
        return errors.Count == 0;
    }

    private static bool TryGetInt(JsonObject schema, string name, out int value)
    {
        value = 0;
        return schema[name] is JsonValue node && node.TryGetValue(out value);
    }

    private static IReadOnlyList<string> GetDeclaredTypes(JsonObject schema)
    {
        if (schema["type"] is JsonValue scalar && scalar.TryGetValue<string>(out var scalarType))
            return [scalarType];

        if (schema["type"] is JsonArray alternatives)
        {
            return alternatives
                .OfType<JsonValue>()
                .Select(value => value.TryGetValue<string>(out var type) ? type : null)
                .Where(type => type is not null)
                .Cast<string>()
                .ToArray();
        }

        return [];
    }

    private static bool IsNullable(JsonObject schema)
        => schema["nullable"] is JsonValue nullable
            && nullable.TryGetValue<bool>(out var value)
            && value;

    private static bool SchemaAllowsNull(JsonObject schema)
    {
        if (IsNullable(schema) || GetDeclaredTypes(schema).Contains("null", StringComparer.Ordinal))
            return true;

        if (schema["enum"] is JsonArray allowed && allowed.Any(node => node is null))
            return true;

        foreach (var keyword in new[] { "oneOf", "anyOf" })
        {
            if (schema[keyword] is JsonArray alternatives
                && alternatives.OfType<JsonObject>().Any(SchemaAllowsNull))
                return true;
        }

        if (schema["allOf"] is JsonArray requirements)
            return requirements.OfType<JsonObject>().All(SchemaAllowsNull);

        return schema["type"] is null
            && schema["oneOf"] is null
            && schema["anyOf"] is null
            && schema["allOf"] is null;
    }

    private static bool TypeMatches(JsonElement value, string type)
        => type switch
        {
            "string" => value.ValueKind == JsonValueKind.String,
            "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
            "number" => value.ValueKind == JsonValueKind.Number,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "array" => value.ValueKind == JsonValueKind.Array,
            "object" => value.ValueKind == JsonValueKind.Object,
            "null" => value.ValueKind == JsonValueKind.Null,
            _ => true
        };

    private static string ToScalar(JsonElement value)
        => value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.Null => "",
            _ => value.GetRawText()
        };

    private static Method ToKiotaMethod(string method)
        => method switch
        {
            "GET" => Method.GET,
            "POST" => Method.POST,
            "PUT" => Method.PUT,
            "PATCH" => Method.PATCH,
            "DELETE" => Method.DELETE,
            _ => throw new InvalidOperationException($"Unsupported catalog method '{method}'.")
        };

    private static string FormatSuccess(HttpResponseMessage response, string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return JsonSerializer.Serialize(new { success = true, status = (int)response.StatusCode });
        if (body.Length > MaximumResultCharacters)
        {
            return JsonSerializer.Serialize(new
            {
                success = true,
                status = (int)response.StatusCode,
                truncated = true,
                response_preview = body[..MaximumResultCharacters],
                next = "Use available filters, pagination, or a smaller limit and execute the operation again."
            });
        }
        try
        {
            using var _ = JsonDocument.Parse(body);
            return body;
        }
        catch (JsonException)
        {
            return JsonSerializer.Serialize(new { success = true, status = (int)response.StatusCode, content = body });
        }
    }

    private static string FormatFailure(ClickUpOperationDescriptor operation, HttpResponseMessage response, string body)
    {
        var detail = string.IsNullOrWhiteSpace(body) ? "No response details were provided." : CollapseWhitespace(body);
        if (detail.Length > MaximumErrorCharacters) detail = detail[..MaximumErrorCharacters] + "...";
        var action = (int)response.StatusCode == 429
            ? "Wait for the limit window to reset, then retry."
            : "Check the operation arguments and your ClickUp access, then retry.";
        return $"Error: ClickUp rejected '{operation.Id}' with status {(int)response.StatusCode} ({response.ReasonPhrase}). {detail} {action}";
    }

    private static string CollapseWhitespace(string value)
        => Whitespace().Replace(value.Replace('\r', ' ').Replace('\n', ' '), " ").Trim();

    [GeneratedRegex("\\{[^{}]+\\}", RegexOptions.CultureInvariant)]
    private static partial Regex PathPlaceholder();

    [GeneratedRegex("\\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();
}
