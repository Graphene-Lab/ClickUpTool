using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIOrchestrator.API;

internal static class ClickUpOperationCatalog
{
    private const string ResourceName = "ClickUpTool.OperationCatalog.json";
    private static readonly Lazy<CatalogDocument> Catalog = new(LoadCatalog);
    private static readonly JsonSerializerOptions OutputOptions = new() { WriteIndented = false };

    internal static IReadOnlyList<ClickUpOperationDescriptor> Operations => Catalog.Value.Operations;

    internal static ClickUpOperationDescriptor? Find(string operation)
        => Operations.FirstOrDefault(x => x.Id.Equals(operation.Trim(), StringComparison.OrdinalIgnoreCase));

    internal static string RenderCatalog(string? scope)
    {
        var requested = scope?.Trim().Trim('.').ToLowerInvariant();
        var matches = string.IsNullOrEmpty(requested)
            ? Operations
            : Operations.Where(x => x.Resource.Equals(requested, StringComparison.OrdinalIgnoreCase)
                || x.Resource.StartsWith(requested + ".", StringComparison.OrdinalIgnoreCase)).ToArray();

        if (matches.Count == 0)
            return UnknownScope(requested!);

        var exactResource = !string.IsNullOrEmpty(requested)
            && matches.Any(x => x.Resource.Equals(requested, StringComparison.OrdinalIgnoreCase));
        var resources = new JsonArray();
        foreach (var group in matches.GroupBy(x => x.Resource).OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var resource = new JsonObject { ["path"] = group.Key };
            if (exactResource && group.Key.Equals(requested, StringComparison.OrdinalIgnoreCase))
            {
                resource["operations"] = new JsonArray(group.OrderBy(x => x.Action, StringComparer.Ordinal)
                    .Select(x => (JsonNode)new JsonObject
                    {
                        ["name"] = x.Action,
                        ["operation"] = x.Id,
                        ["summary"] = x.Summary
                    }).ToArray());
            }
            else
            {
                resource["operations"] = new JsonArray(group.Select(x => x.Action).Distinct(StringComparer.Ordinal)
                    .OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
            }
            resources.Add(resource);
        }

        return new JsonObject
        {
            ["scope"] = string.IsNullOrEmpty(requested) ? "all" : requested,
            ["resources"] = resources,
            ["next"] = $"Call {Utility.ToSnakeCase(nameof(ClickUpTool.DescribeOperation))} with a complete resource.action operation path before executing it."
        }.ToJsonString(OutputOptions);
    }

    internal static string Describe(string operation)
    {
        var descriptor = Find(operation);
        if (descriptor is null)
        {
            var scoped = RenderCatalog(operation);
            return scoped.StartsWith("Error:", StringComparison.Ordinal) ? UnknownOperation(operation) : scoped;
        }

        var contract = OperationContract.Create(descriptor);
        var result = new JsonObject
        {
            ["operation"] = descriptor.Id,
            ["summary"] = descriptor.Summary,
            ["description"] = descriptor.Description,
            ["input_schema"] = contract.InputSchema.DeepClone(),
            ["example_arguments"] = contract.ExampleArguments.DeepClone(),
            ["returns"] = "ClickUp result as JSON, or an Error: message with a corrective action."
        };
        return result.ToJsonString(OutputOptions);
    }

    internal static string UnknownOperation(string operation)
    {
        var query = operation.Trim();
        var last = query.Split('.', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? query;
        var suggestions = Operations
            .Where(x => x.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                || x.Id.Contains(last, StringComparison.OrdinalIgnoreCase)
                || x.Summary.Contains(last, StringComparison.OrdinalIgnoreCase))
            .Select(x => x.Id)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .ToArray();
        var hint = suggestions.Length == 0
            ? $"Call {Utility.ToSnakeCase(nameof(ClickUpTool.GetCatalog))}() to see valid operation paths."
            : $"Closest operations: {string.Join(", ", suggestions)}.";
        return $"Error: ClickUp operation '{operation}' is not in the catalog. {hint}";
    }

    private static string UnknownScope(string scope)
    {
        var roots = Operations.Select(x => x.Resource.Split('.')[0]).Distinct(StringComparer.OrdinalIgnoreCase);
        return $"Error: ClickUp catalog scope '{scope}' was not found. Available roots: {string.Join(", ", roots)}. Call {Utility.ToSnakeCase(nameof(ClickUpTool.GetCatalog))}() without a scope to see the complete tree.";
    }

    private static CatalogDocument LoadCatalog()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded ClickUp operation catalog '{ResourceName}' was not found.");
        var catalog = JsonSerializer.Deserialize<CatalogDocument>(stream, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? throw new InvalidOperationException("The embedded ClickUp operation catalog is empty.");
        if (catalog.SchemaVersion != 1 || catalog.Operations.Count == 0)
            throw new InvalidOperationException("The embedded ClickUp operation catalog has an unsupported format.");
        return catalog;
    }
}

internal sealed class OperationContract
{
    private OperationContract(
        JsonObject inputSchema,
        JsonObject exampleArguments,
        IReadOnlyList<string> bodyPropertyNames,
        bool bodyIsNested,
        bool isMultipart,
        string? multipartFileFieldName)
    {
        InputSchema = inputSchema;
        ExampleArguments = exampleArguments;
        BodyPropertyNames = bodyPropertyNames;
        BodyIsNested = bodyIsNested;
        IsMultipart = isMultipart;
        MultipartFileFieldName = multipartFileFieldName;
    }

    internal JsonObject InputSchema { get; }
    internal JsonObject ExampleArguments { get; }
    internal IReadOnlyList<string> BodyPropertyNames { get; }
    internal bool BodyIsNested { get; }
    internal bool IsMultipart { get; }
    internal string? MultipartFileFieldName { get; }

    internal static OperationContract Create(ClickUpOperationDescriptor operation)
    {
        var properties = new JsonObject();
        var required = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var bodyPropertyNames = new List<string>();
        var example = new JsonObject();

        foreach (var parameter in operation.Parameters)
        {
            var schema = ParseNode(parameter.Schema) as JsonObject ?? new JsonObject();
            if (!string.IsNullOrWhiteSpace(parameter.Description))
                schema["description"] = parameter.Description;
            properties[parameter.Name] = schema;
            if (parameter.Required)
                required.Add(parameter.Name);
        }

        var bodyIsNested = false;
        var isMultipart = operation.RequestBody?.ContentType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase) == true;
        string? multipartFileFieldName = null;
        if (operation.RequestBody is { } requestBody)
        {
            if (isMultipart)
            {
                if (TryGetObjectShape(requestBody.Schema, out var bodyProperties, out var bodyRequired))
                {
                    foreach (var pair in bodyProperties)
                    {
                        // Binary form fields are represented by file_paths below.
                        if (pair.Key.Equals("attachment", StringComparison.OrdinalIgnoreCase) || ContainsBinaryFormat(pair.Value))
                        {
                            multipartFileFieldName ??= pair.Key;
                            continue;
                        }
                        properties[pair.Key] = pair.Value?.DeepClone();
                        bodyPropertyNames.Add(pair.Key);
                        if (bodyRequired.Contains(pair.Key)) required.Add(pair.Key);
                    }
                }
                properties["file_paths"] = new JsonObject
                {
                    ["type"] = "array",
                    ["minItems"] = 1,
                    ["items"] = new JsonObject { ["type"] = "string" },
                    ["description"] = "Workspace-relative files to upload. Use paths returned by a file tool or supplied by the user."
                };
                required.Add("file_paths");
            }
            else if (TryGetObjectShape(requestBody.Schema, out var bodyProperties, out var bodyRequired)
                && !bodyProperties.Any(x => properties.ContainsKey(x.Key)))
            {
                foreach (var pair in bodyProperties)
                {
                    properties[pair.Key] = pair.Value?.DeepClone();
                    bodyPropertyNames.Add(pair.Key);
                    if (bodyRequired.Contains(pair.Key)) required.Add(pair.Key);
                }
                if (requestBody.Required && bodyProperties.Count == 0)
                {
                    properties["body"] = ParseNode(requestBody.Schema);
                    required.Add("body");
                    bodyIsNested = true;
                }
            }
            else
            {
                properties["body"] = ParseNode(requestBody.Schema);
                if (requestBody.Required) required.Add("body");
                bodyIsNested = true;
            }
        }

        foreach (var name in required.OrderBy(x => x, StringComparer.Ordinal))
        {
            if (properties[name] is { } schema)
                example[name] = BuildExample(schema, name);
        }

        var inputSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = new JsonArray(required.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
            ["additionalProperties"] = false
        };
        return new OperationContract(inputSchema, example, bodyPropertyNames, bodyIsNested, isMultipart, multipartFileFieldName);
    }

    internal static bool TryGetObjectShape(JsonElement schema, out JsonObject properties, out HashSet<string> required)
    {
        properties = new JsonObject();
        required = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        MergeObjectShape(schema, properties, required);
        return properties.Count > 0 || SchemaHasObjectType(schema);
    }

    private static void MergeObjectShape(JsonElement schema, JsonObject properties, HashSet<string> required)
    {
        if (schema.ValueKind != JsonValueKind.Object) return;
        if (schema.TryGetProperty("properties", out var rawProperties) && rawProperties.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in rawProperties.EnumerateObject())
                properties[property.Name] = ParseNode(property.Value);
        }
        if (schema.TryGetProperty("required", out var rawRequired) && rawRequired.ValueKind == JsonValueKind.Array)
            foreach (var item in rawRequired.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String) required.Add(item.GetString()!);
        if (schema.TryGetProperty("allOf", out var allOf) && allOf.ValueKind == JsonValueKind.Array)
            foreach (var part in allOf.EnumerateArray())
                MergeObjectShape(part, properties, required);
    }

    private static bool SchemaHasObjectType(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object) return false;
        if (schema.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "object") return true;
        return schema.TryGetProperty("allOf", out var allOf) && allOf.ValueKind == JsonValueKind.Array
            && allOf.EnumerateArray().Any(SchemaHasObjectType);
    }

    private static JsonNode? BuildExample(JsonNode schema, string name)
    {
        if (schema is not JsonObject obj) return null;
        if (obj["example"] is { } explicitExample) return explicitExample.DeepClone();
        if (obj["default"] is { } defaultValue) return defaultValue.DeepClone();
        if (obj["const"] is { } constantValue) return constantValue.DeepClone();
        if (obj["enum"] is JsonArray values && values.Count > 0) return values[0]?.DeepClone();
        var type = GetSchemaType(obj);
        if (type is null)
        {
            foreach (var keyword in new[] { "oneOf", "anyOf" })
            {
                if (obj[keyword] is not JsonArray alternatives) continue;
                var preferred = alternatives.OfType<JsonObject>()
                    .FirstOrDefault(candidate => GetSchemaType(candidate) != "null")
                    ?? alternatives.OfType<JsonObject>().FirstOrDefault();
                if (preferred is not null) return BuildExample(preferred, name);
            }
            if (obj["allOf"] is JsonArray || obj["properties"] is JsonObject)
                type = "object";
        }
        return type switch
        {
            "integer" => JsonValue.Create(1),
            "number" => JsonValue.Create(1),
            "boolean" => JsonValue.Create(false),
            "array" => BuildArrayExample(obj, name),
            "object" => BuildObjectExample(obj),
            "null" => null,
            _ => JsonValue.Create(name.EndsWith("_id", StringComparison.OrdinalIgnoreCase) ? "replace_with_id" : "replace_with_value")
        };
    }

    private static JsonObject BuildObjectExample(JsonObject schema)
    {
        var output = new JsonObject();
        var schemaElement = JsonSerializer.SerializeToElement(schema);
        if (!TryGetObjectShape(schemaElement, out var properties, out var required)) return output;
        foreach (var requiredName in required.OrderBy(x => x, StringComparer.Ordinal))
        {
            if (properties[requiredName] is { } propertySchema)
                output[requiredName] = BuildExample(propertySchema, requiredName);
        }
        return output;
    }

    private static JsonArray BuildArrayExample(JsonObject schema, string name)
    {
        var output = new JsonArray();
        var count = schema["minItems"] is JsonValue minimum && minimum.TryGetValue<int>(out var minItems)
            ? Math.Max(0, minItems)
            : 0;
        if (schema["items"] is not { } itemSchema) return output;
        var itemName = name.EndsWith('s') && name.Length > 1 ? name[..^1] : "item";
        for (var index = 0; index < count; index++)
            output.Add(BuildExample(itemSchema, itemName));
        return output;
    }

    private static string? GetSchemaType(JsonObject schema)
    {
        if (schema["type"] is JsonValue scalar && scalar.TryGetValue<string>(out var scalarType))
            return scalarType;

        if (schema["type"] is JsonArray alternatives)
        {
            string? nullType = null;
            foreach (var alternative in alternatives)
            {
                if (alternative is JsonValue value
                    && value.TryGetValue<string>(out var candidate))
                {
                    if (!string.Equals(candidate, "null", StringComparison.OrdinalIgnoreCase))
                        return candidate;
                    nullType = candidate;
                }
            }
            return nullType;
        }

        return schema["properties"] is JsonObject ? "object" : null;
    }

    private static JsonNode? ParseNode(JsonElement value)
        => value.ValueKind == JsonValueKind.Undefined ? null : JsonNode.Parse(value.GetRawText());

    private static bool ContainsBinaryFormat(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            if (obj["format"] is JsonValue format
                && format.TryGetValue<string>(out var value)
                && value.Equals("binary", StringComparison.OrdinalIgnoreCase))
                return true;
            return obj.Any(property => ContainsBinaryFormat(property.Value));
        }
        return node is JsonArray array && array.Any(ContainsBinaryFormat);
    }
}

internal sealed class CatalogDocument
{
    public int SchemaVersion { get; set; }
    public List<ClickUpOperationDescriptor> Operations { get; set; } = [];
}

internal sealed class ClickUpOperationDescriptor
{
    public string Id { get; set; } = "";
    public string Resource { get; set; } = "";
    public string Action { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Description { get; set; } = "";
    public string ApiVersion { get; set; } = "";
    public string OperationId { get; set; } = "";
    public string Method { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string Path { get; set; } = "";
    public List<ClickUpParameterDescriptor> Parameters { get; set; } = [];
    public ClickUpRequestBodyDescriptor? RequestBody { get; set; }
    public bool Deprecated { get; set; }
}

internal sealed class ClickUpParameterDescriptor
{
    public string Name { get; set; } = "";
    public string Location { get; set; } = "";
    public bool Required { get; set; }
    public string Description { get; set; } = "";
    public string Style { get; set; } = "";
    public bool? Explode { get; set; }
    public JsonElement Schema { get; set; }
}

internal sealed class ClickUpRequestBodyDescriptor
{
    public bool Required { get; set; }
    public string ContentType { get; set; } = "";
    public string Description { get; set; } = "";
    public JsonElement Schema { get; set; }
}
