using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

internal static partial class Program
{
    private static readonly string[] HttpMethods = ["get", "post", "put", "patch", "delete"];
    private static readonly HashSet<string> ListWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "Attachments", "Channels", "Comments", "Docs", "Entries", "Fields", "Followers",
        "Folders", "Goals", "Groups", "Items", "Lists", "Members", "Pages", "Reactions",
        "Replies", "Roles", "Spaces", "Subtypes", "Tags", "Tasks", "Teams", "Templates",
        "Users", "Views", "Webhooks"
    };

    private static readonly HashSet<string> SchemaKeywords = new(StringComparer.Ordinal)
    {
        "type", "title", "description", "format", "nullable", "enum", "const", "default", "example", "examples",
        "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "multipleOf", "minLength", "maxLength", "pattern",
        "minItems", "maxItems", "uniqueItems", "minProperties", "maxProperties", "properties", "required", "items",
        "additionalProperties", "allOf", "anyOf", "oneOf", "not", "readOnly", "writeOnly", "deprecated"
    };

    public static int Main(string[] args)
    {
        if (args.Length != 3)
        {
            Console.Error.WriteLine("Usage: ClickUp.CatalogGenerator <v2-spec.json> <v3-spec.json> <output.json>");
            return 2;
        }

        try
        {
            var operations = new List<JsonObject>();
            AddOperations(args[0], "v2", operations);
            AddOperations(args[1], "v3", operations);

            var duplicates = operations
                .GroupBy(x => x["id"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase)
                .Where(x => x.Count() > 1)
                .ToArray();
            if (duplicates.Length > 0)
            {
                var detail = string.Join(", ", duplicates.Select(x =>
                    $"{x.Key}: {string.Join(" / ", x.Select(y => y["operationId"]!.GetValue<string>()))}"));
                throw new InvalidOperationException($"Duplicate public operation names: {detail}");
            }
            var resources = operations.Select(x => x["resource"]!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var ambiguous = operations.Where(x => resources.Contains(x["id"]!.GetValue<string>())).ToArray();
            if (ambiguous.Length > 0)
                throw new InvalidOperationException($"Operation names collide with resource paths: {string.Join(", ", ambiguous.Select(x => x["id"]!.GetValue<string>()))}");

            operations.Sort((left, right) => string.Compare(
                left["id"]!.GetValue<string>(), right["id"]!.GetValue<string>(), StringComparison.Ordinal));

            var output = new JsonObject
            {
                ["schemaVersion"] = 1,
                ["operations"] = new JsonArray(operations.Select(x => (JsonNode)x).ToArray())
            };

            var outputPath = Path.GetFullPath(args[2]);
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            File.WriteAllText(outputPath, output.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
            Console.WriteLine($"Generated {operations.Count} ClickUp operations at {outputPath}.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static void AddOperations(string specPath, string version, List<JsonObject> output)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(specPath));
        var root = document.RootElement;
        var baseUrl = root.GetProperty("servers")[0].GetProperty("url").GetString()
            ?? throw new InvalidOperationException($"The {version} specification has no server URL.");

        foreach (var pathProperty in root.GetProperty("paths").EnumerateObject())
        {
            var pathItem = ResolveReference(root, pathProperty.Value);
            foreach (var method in HttpMethods)
            {
                if (!pathItem.TryGetProperty(method, out var rawOperation))
                    continue;

                var operation = ResolveReference(root, rawOperation);
                var operationId = GetString(operation, "operationId");
                if (string.IsNullOrWhiteSpace(operationId))
                    throw new InvalidOperationException($"{version.ToUpperInvariant()} {method.ToUpperInvariant()} {pathProperty.Name} has no operationId.");

                // Authentication setup is host configuration, never an agent operation.
                if (operationId.Equals("GetAccessToken", StringComparison.OrdinalIgnoreCase))
                    continue;

                var tag = operation.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array
                    ? tags.EnumerateArray().Select(x => x.GetString()).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? ""
                    : "";
                var resource = GetResource(version, pathProperty.Name, tag);
                var action = GetAction(method, pathProperty.Name, operationId);

                var parameters = new JsonArray();
                foreach (var parameter in EnumerateParameters(root, pathItem, operation))
                {
                    var name = GetString(parameter, "name");
                    var location = GetString(parameter, "in").ToLowerInvariant();
                    if (string.IsNullOrWhiteSpace(name) || (location != "path" && location != "query"))
                        continue;

                    var schema = parameter.TryGetProperty("schema", out var rawSchema)
                        ? ResolveSchema(root, rawSchema, [], 0)
                        : new JsonObject { ["type"] = "string" };
                    parameters.Add(new JsonObject
                    {
                        ["name"] = name,
                        ["location"] = location,
                        ["required"] = location == "path" || GetBool(parameter, "required"),
                        ["description"] = CleanText(GetString(parameter, "description")),
                        ["style"] = GetString(parameter, "style"),
                        ["explode"] = parameter.TryGetProperty("explode", out var explode) && explode.ValueKind is JsonValueKind.True or JsonValueKind.False
                            ? JsonValue.Create(explode.GetBoolean())
                            : null,
                        ["schema"] = schema
                    });
                }

                JsonObject? requestBody = null;
                if (operation.TryGetProperty("requestBody", out var rawRequestBody))
                {
                    var body = ResolveReference(root, rawRequestBody);
                    if (body.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Object)
                    {
                        var media = SelectMediaType(content);
                        if (media is { } selected && selected.Value.TryGetProperty("schema", out var bodySchema))
                        {
                            requestBody = new JsonObject
                            {
                                ["required"] = GetBool(body, "required"),
                                ["contentType"] = selected.Name,
                                ["description"] = CleanText(GetString(body, "description")),
                                ["schema"] = ResolveSchema(root, bodySchema, [], 0)
                            };
                        }
                    }
                }

                // ClickUp's current v3 attachment write schema describes a filename but no
                // binary form field. Include the endpoint automatically once a refreshed public
                // schema defines the bytes; until then, exposing it would require guessing.
                if (operationId.Equals("postEntityAttachment", StringComparison.OrdinalIgnoreCase)
                    && !ContainsBinarySchema(requestBody?["schema"]))
                    continue;

                output.Add(new JsonObject
                {
                    ["id"] = $"{resource}.{action}",
                    ["resource"] = resource,
                    ["action"] = action,
                    ["summary"] = CleanText(GetString(operation, "summary")),
                    ["description"] = CleanText(GetString(operation, "description")),
                    ["apiVersion"] = version,
                    ["operationId"] = operationId,
                    ["method"] = method.ToUpperInvariant(),
                    ["baseUrl"] = baseUrl.TrimEnd('/'),
                    ["path"] = pathProperty.Name,
                    ["parameters"] = parameters,
                    ["requestBody"] = requestBody,
                    ["deprecated"] = GetBool(operation, "deprecated")
                });
            }
        }
    }

    private static bool ContainsBinarySchema(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            if (obj["format"] is JsonValue format
                && format.TryGetValue<string>(out var value)
                && value.Equals("binary", StringComparison.OrdinalIgnoreCase))
                return true;
            return obj.Any(property => ContainsBinarySchema(property.Value));
        }
        return node is JsonArray array && array.Any(ContainsBinarySchema);
    }

    private static IEnumerable<JsonElement> EnumerateParameters(JsonElement root, JsonElement pathItem, JsonElement operation)
    {
        var merged = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        Add(pathItem);
        Add(operation);
        return merged.Values;

        void Add(JsonElement owner)
        {
            if (!owner.TryGetProperty("parameters", out var parameters) || parameters.ValueKind != JsonValueKind.Array)
                return;
            foreach (var raw in parameters.EnumerateArray())
            {
                var parameter = ResolveReference(root, raw);
                var key = $"{GetString(parameter, "in")}:{GetString(parameter, "name")}";
                merged[key] = parameter;
            }
        }
    }

    private static MediaType? SelectMediaType(JsonElement content)
    {
        foreach (var preferred in new[] { "application/json", "multipart/form-data", "application/x-www-form-urlencoded" })
            if (content.TryGetProperty(preferred, out var value))
                return new MediaType(preferred, value);
        foreach (var property in content.EnumerateObject())
            return new MediaType(property.Name, property.Value);
        return null;
    }

    private static JsonNode ResolveSchema(JsonElement root, JsonElement schema, HashSet<string> stack, int depth)
    {
        if (depth > 24)
            return new JsonObject { ["type"] = "object", ["description"] = "Nested values continue recursively." };

        if (schema.ValueKind == JsonValueKind.True)
            return new JsonObject();
        if (schema.ValueKind == JsonValueKind.False)
            return new JsonObject { ["not"] = new JsonObject() };
        if (schema.ValueKind != JsonValueKind.Object)
            return JsonNode.Parse(schema.GetRawText()) ?? new JsonObject();

        if (schema.TryGetProperty("$ref", out var referenceElement))
        {
            var reference = referenceElement.GetString() ?? "";
            if (!stack.Add(reference))
                return new JsonObject { ["type"] = "object", ["description"] = "Recursive value; use the same object shape." };
            var resolved = ResolveSchema(root, ResolvePointer(root, reference), stack, depth + 1);
            stack.Remove(reference);
            if (resolved is JsonObject resolvedObject)
            {
                foreach (var sibling in schema.EnumerateObject().Where(x => x.Name != "$ref"))
                    resolvedObject[sibling.Name] = ResolveSchemaChild(root, sibling.Name, sibling.Value, stack, depth + 1);
            }
            return resolved;
        }

        var output = new JsonObject();
        foreach (var property in schema.EnumerateObject())
        {
            if (SchemaKeywords.Contains(property.Name))
                output[property.Name] = ResolveSchemaChild(root, property.Name, property.Value, stack, depth + 1);
        }
        return output;
    }

    private static JsonNode? ResolveSchemaChild(JsonElement root, string name, JsonElement value, HashSet<string> stack, int depth)
    {
        if (name == "properties" && value.ValueKind == JsonValueKind.Object)
        {
            var properties = new JsonObject();
            foreach (var property in value.EnumerateObject())
            {
                var resolved = ResolveSchema(root, property.Value, new HashSet<string>(stack), depth);
                if (resolved is JsonObject obj && obj["readOnly"]?.GetValue<bool>() == true)
                    continue;
                properties[property.Name] = resolved;
            }
            return properties;
        }
        if (name is "items" or "not" or "additionalProperties")
            return value.ValueKind is JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False
                ? ResolveSchema(root, value, new HashSet<string>(stack), depth)
                : JsonNode.Parse(value.GetRawText());
        if ((name is "allOf" or "anyOf" or "oneOf") && value.ValueKind == JsonValueKind.Array)
            return new JsonArray(value.EnumerateArray().Select(x => ResolveSchema(root, x, new HashSet<string>(stack), depth)).ToArray());
        if (name is "description" or "title")
            return JsonValue.Create(CleanText(value.GetString() ?? ""));
        return JsonNode.Parse(value.GetRawText());
    }

    private static string GetResource(string version, string path, string tag)
    {
        var lower = path.ToLowerInvariant();
        if (version == "v3")
        {
            if (lower.Contains("/chat/channels") && lower.Contains("/messages")) return "workspace.chat.message";
            if (lower.Contains("/chat/channels") && lower.Contains("/followers")) return "workspace.chat.channel.follower";
            if (lower.Contains("/chat/channels") && lower.Contains("/members")) return "workspace.chat.channel.member";
            if (lower.Contains("/chat/channels")) return "workspace.chat.channel";
            if (lower.Contains("/chat/messages") && lower.Contains("/reactions")) return "workspace.chat.message.reaction";
            if (lower.Contains("/chat/messages") && lower.Contains("/replies")) return "workspace.chat.message.reply";
            if (lower.Contains("/chat/messages") && lower.Contains("/tagged_users")) return "workspace.chat.message.tagged_user";
            if (lower.Contains("/chat/messages")) return "workspace.chat.message";
            if (lower.Contains("/docs/") && lower.Contains("/pages")) return "workspace.doc.page";
            if (lower.Contains("/docs/") && lower.Contains("/page_listing")) return "workspace.doc.page_listing";
            if (lower.Contains("/docs")) return "workspace.doc";
            if (lower.Contains("/attachments")) return "workspace.attachment";
            if (lower.Contains("/auditlogs")) return "workspace.audit_log";
            if (lower.Contains("/acls")) return "workspace.access";
            if (lower.Contains("/comments/types")) return "workspace.comment.subtype";
            if (lower.Contains("/tasks")) return lower.Contains("time_estimates_by_user") ? "workspace.task.time_estimate" : "workspace.task";
        }

        var normalizedTag = tag.Trim().ToLowerInvariant();
        return normalizedTag switch
        {
            "attachments" => lower.StartsWith("/task/") ? "workspace.task.attachment" : "workspace.attachment",
            "authorization" => "account",
            "workspaces" => "workspace",
            "task checklists" => lower.Contains("checklist_item") ? "workspace.task.checklist.item" : "workspace.task.checklist",
            "comments" => CommentResource(lower),
            "custom fields" => ContextResource(lower, "custom_field"),
            "task relationships" => lower.Contains("/dependency") ? "workspace.task.dependency" : "workspace.task.link",
            "folders" => lower.StartsWith("/space/") ? "workspace.space.folder" : "workspace.folder",
            "goals" => lower.Contains("key_result") ? "workspace.goal.key_result" : "workspace.goal",
            "guests" => ContextResource(lower, "guest"),
            "lists" => lower.StartsWith("/folder/") ? "workspace.folder.list" : lower.StartsWith("/space/") ? "workspace.space.list" : "workspace.list",
            "members" => ContextResource(lower, "member"),
            "roles" => "workspace.role",
            "shared hierarchy" => "workspace.shared_hierarchy",
            "spaces" => "workspace.space",
            "tags" => ContextResource(lower, "tag"),
            "tasks" => lower.StartsWith("/list/") ? "workspace.list.task" : "workspace.task",
            "templates" => lower.Contains("tasktemplate") ? "workspace.task.template" : lower.Contains("list_template") ? "workspace.list.template" : "workspace.folder.template",
            "custom task types" => "workspace.custom_task_type",
            "user groups" => "workspace.group",
            "time tracking (legacy)" => "workspace.task.time_entry",
            "time tracking" => "workspace.time_entry",
            "users" => "workspace.user",
            "views" => lower.StartsWith("/view/") && lower.EndsWith("/task") ? "workspace.view.task" : ContextResource(lower, "view"),
            "webhooks" => "workspace.webhook",
            _ => "workspace." + Singularize(ToSnakeCase(string.IsNullOrWhiteSpace(tag) ? "operation" : tag))
        };
    }

    private static string CommentResource(string path)
    {
        if (path.StartsWith("/task/")) return "workspace.task.comment";
        if (path.StartsWith("/view/")) return "workspace.view.comment";
        if (path.StartsWith("/list/")) return "workspace.list.comment";
        return path.Contains("/reply") ? "workspace.comment.reply" : "workspace.comment";
    }

    private static string ContextResource(string path, string child)
    {
        foreach (var parent in new[] { "task", "list", "folder", "space" })
            if (path.StartsWith($"/{parent}/", StringComparison.Ordinal))
                return $"workspace.{parent}.{child}";
        return $"workspace.{child}";
    }

    private static string GetAction(string method, string path, string operationId)
    {
        var id = ToSnakeCase(operationId.Replace("'", ""));
        var compactId = NonWord().Replace(operationId, "").ToLowerInvariant();
        if (compactId == "getauthorizedteams") return "list_workspaces";
        if (compactId == "getspaces") return "list_spaces";
        if (id.Contains("from_template", StringComparison.Ordinal)) return "create_from_template";
        if (compactId.Contains("bulktaskstimeinstatus", StringComparison.Ordinal)) return "get_bulk_time_in_status";
        if (compactId.Contains("taskstimeinstatus", StringComparison.Ordinal)) return "get_time_in_status";
        if (id is "get_workspace_seats" or "get_workspaceseats") return "get_seats";
        if (id is "get_workspace_plan" or "get_workspaceplan") return "get_plan";
        if (id.Contains("location_chat_channel", StringComparison.Ordinal)) return "create_for_location";
        if (id.Contains("direct_message_chat_channel", StringComparison.Ordinal)) return "create_direct_message";
        if (compactId.Contains("timeentryhistory", StringComparison.Ordinal)) return "list_history";
        if (compactId.Contains("runningtimeentry", StringComparison.Ordinal)) return "get_current";
        if (compactId == "getchatmessages") return "list";
        if (compactId.StartsWith("gettimeentrieswithinadaterange", StringComparison.Ordinal)) return "list";
        if (compactId.StartsWith("getalltagsfromtimeentries", StringComparison.Ordinal)) return "list_tags";
        if (compactId.StartsWith("addtagsfromtimeentries", StringComparison.Ordinal)) return "add_tags";
        if (compactId.StartsWith("changetagnamesfromtimeentries", StringComparison.Ordinal)) return "rename_tags";
        if (compactId.StartsWith("removetagsfromtimeentries", StringComparison.Ordinal)) return "remove_tags";
        if (compactId.StartsWith("startatimeentry", StringComparison.Ordinal)) return "start";
        if (compactId.StartsWith("stopatimeentry", StringComparison.Ordinal)) return "stop";
        if (id.StartsWith("search_", StringComparison.Ordinal)) return "search";
        if (id.StartsWith("query_", StringComparison.Ordinal)) return "query";
        if (id.StartsWith("replace_", StringComparison.Ordinal)) return "replace";
        if (id.StartsWith("set_", StringComparison.Ordinal)) return "set";
        if (id.StartsWith("remove_", StringComparison.Ordinal)) return "remove";
        if (id.StartsWith("add_", StringComparison.Ordinal)) return "add";
        if (id.StartsWith("invite_", StringComparison.Ordinal)) return "invite";
        if (id.StartsWith("move_", StringComparison.Ordinal)) return "move";
        if (id.StartsWith("merge_", StringComparison.Ordinal)) return "merge";
        if (id.StartsWith("start_", StringComparison.Ordinal)) return "start";
        if (id.StartsWith("stop_", StringComparison.Ordinal)) return "stop";
        if (id.StartsWith("track", StringComparison.Ordinal)) return "track";
        if (id.StartsWith("edit_", StringComparison.Ordinal) || id.StartsWith("update_", StringComparison.Ordinal) || id.StartsWith("patch_", StringComparison.Ordinal) || id.StartsWith("public_patch", StringComparison.Ordinal)) return "update";
        if (id.StartsWith("delete_", StringComparison.Ordinal)) return "delete";
        if (id.StartsWith("create_", StringComparison.Ordinal) || id.StartsWith("post_", StringComparison.Ordinal)) return "create";
        if (id.StartsWith("get_", StringComparison.Ordinal) || id.StartsWith("fetch_", StringComparison.Ordinal))
            return IsListOperation(path, operationId) ? "list" : "get";
        return method switch
        {
            "get" => IsListOperation(path, operationId) ? "list" : "get",
            "post" => "create",
            "put" or "patch" => "update",
            "delete" => "delete",
            _ => id
        };
    }

    private static bool IsListOperation(string path, string operationId)
    {
        var words = ToSnakeCase(operationId.Replace("'", "")).Split('_', StringSplitOptions.RemoveEmptyEntries);
        if (words.Any(ListWords.Contains)) return true;
        if (words.Any(x => x.Equals("Filtered", StringComparison.OrdinalIgnoreCase) || x.Equals("Available", StringComparison.OrdinalIgnoreCase) || x.Equals("Accessible", StringComparison.OrdinalIgnoreCase))) return true;
        var last = path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        return !last.StartsWith('{') && last is "team" or "group";
    }

    private static string Singularize(string value)
    {
        if (value.EndsWith("ies", StringComparison.Ordinal)) return value[..^3] + "y";
        if (value.EndsWith("ses", StringComparison.Ordinal)) return value[..^2];
        return value.EndsWith('s') && !value.EndsWith("ss", StringComparison.Ordinal) ? value[..^1] : value;
    }

    private static string ToSnakeCase(string value)
    {
        var withBoundaries = CamelBoundary().Replace(value, "$1_$2");
        return NonWord().Replace(withBoundaries, "_").Trim('_').ToLowerInvariant();
    }

    private static string CleanText(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var cleaned = Regex.Replace(value.Replace("\\\n", " ").Replace('\r', ' ').Replace('\n', ' '), @"\s+", " ").Trim();
        return cleaned.Length <= 2000 ? cleaned : cleaned[..1997] + "...";
    }

    private static JsonElement ResolveReference(JsonElement root, JsonElement element)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty("$ref", out var reference)
            ? ResolvePointer(root, reference.GetString() ?? "")
            : element;

    private static JsonElement ResolvePointer(JsonElement root, string reference)
    {
        if (!reference.StartsWith("#/", StringComparison.Ordinal))
            throw new InvalidOperationException($"Only local OpenAPI references are supported: {reference}");
        var current = root;
        foreach (var rawPart in reference[2..].Split('/'))
        {
            var part = rawPart.Replace("~1", "/").Replace("~0", "~");
            current = current.GetProperty(part);
        }
        return current;
    }

    private static string GetString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static bool GetBool(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private readonly record struct MediaType(string Name, JsonElement Value);

    [GeneratedRegex("([a-z0-9])([A-Z])", RegexOptions.CultureInvariant)]
    private static partial Regex CamelBoundary();

    [GeneratedRegex("[^A-Za-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex NonWord();
}
