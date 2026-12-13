using AIOrchestrator.API;
using System.Net;
using System.Text;
using System.Text.Json;
using UISupportGeneric;

var failures = new List<string>();

void Check(bool condition, string name, string? detail = null)
{
    if (condition)
    {
        Console.WriteLine($"PASS {name}");
        return;
    }
    failures.Add(name);
    Console.WriteLine($"FAIL {name}{(detail is null ? "" : $": {detail}")}");
}

static JsonElement Json(string value)
{
    using var document = JsonDocument.Parse(value);
    return document.RootElement.Clone();
}

using var unconfiguredHttp = new HttpClient(new RecordingHandler());
using var tool = new ClickUpTool(null, unconfiguredHttp);

Check(ClickUpOperationCatalog.Operations.Count == 171, "catalog includes all operations with deterministic request schemas",
    $"count={ClickUpOperationCatalog.Operations.Count}");
Check(ClickUpOperationCatalog.Find("workspace.chat.message.create")?.OperationId == "createChatMessage",
    "stable semantic operation path maps to ClickUp chat creation");
Check(ClickUpOperationCatalog.Find("workspace.list_workspaces") is not null,
    "workspace listing does not collide with the workspace.list resource");
Check(ClickUpOperationCatalog.Operations.All(x => x.OperationId != "GetAccessToken" && x.OperationId != "postEntityAttachment"),
    "credential exchange and incomplete v3 upload schema stay outside the agent surface");

var operationDescriptionSizes = new List<(string Id, int Length)>();
var unresolvedDescriptions = new List<string>();
var invalidGeneratedExamples = new List<string>();
foreach (var operation in ClickUpOperationCatalog.Operations)
{
    var operationDescription = ClickUpOperationCatalog.Describe(operation.Id);
    using var parsedDescription = JsonDocument.Parse(operationDescription);
    if (operationDescription.Contains("$ref", StringComparison.Ordinal)) unresolvedDescriptions.Add(operation.Id);
    operationDescriptionSizes.Add((operation.Id, operationDescription.Length));
    var exampleArguments = parsedDescription.RootElement.GetProperty("example_arguments");
    var exampleError = ClickUpRequestExecutor.Validate(exampleArguments, OperationContract.Create(operation));
    if (exampleError is not null) invalidGeneratedExamples.Add($"{operation.Id}: {exampleError}");
}
Check(unresolvedDescriptions.Count == 0, "all operation descriptions are valid JSON with resolved schemas",
    string.Join(", ", unresolvedDescriptions));
Check(invalidGeneratedExamples.Count == 0, "every generated argument example matches its operation schema",
    string.Join(" | ", invalidGeneratedExamples.Take(10)));

var catalog = tool.GetCatalog();
using (var catalogDocument = JsonDocument.Parse(catalog))
{
    var resources = catalogDocument.RootElement.GetProperty("resources");
    Check(resources.GetArrayLength() >= 50, "default catalog returns the complete compact resource tree");
    Check(resources.EnumerateArray().Any(x => x.GetProperty("path").GetString() == "workspace.chat.message"),
        "catalog exposes chat messages");
}
Check(catalog.Length < 12_000, "complete catalog stays compact", $"characters={catalog.Length}, estimated tokens≈{catalog.Length / 4}");

var scopedCatalog = tool.GetCatalog("workspace.chat.message");
Check(scopedCatalog.Contains("Send a message", StringComparison.Ordinal), "resource scope adds short operation summaries");
Check(scopedCatalog.Contains("workspace.chat.message.create", StringComparison.Ordinal), "resource scope returns complete operation paths");

var description = tool.DescribeOperation("workspace.chat.message.create");
using (var descriptionDocument = JsonDocument.Parse(description))
{
    var root = descriptionDocument.RootElement;
    var schema = root.GetProperty("input_schema");
    var properties = schema.GetProperty("properties");
    var required = schema.GetProperty("required").EnumerateArray().Select(x => x.GetString()).ToHashSet();
    Check(properties.GetProperty("workspace_id").GetProperty("type").GetString() == "integer", "description includes typed path arguments");
    Check(properties.GetProperty("followers").GetProperty("type").GetString() == "array", "description preserves nested request field types");
    Check(required.SetEquals(["workspace_id", "channel_id", "type", "content"]), "description merges required path and body fields",
        string.Join(",", required));
    Check(root.GetProperty("example_arguments").GetProperty("type").GetString() == "message", "description returns directly usable JSON argument shape");
}
Check(!description.Contains("apiVersion", StringComparison.OrdinalIgnoreCase)
    && !description.Contains("operationId", StringComparison.OrdinalIgnoreCase)
    && !description.Contains("/workspaces/", StringComparison.OrdinalIgnoreCase)
    && !description.Contains("\"POST\"", StringComparison.Ordinal),
    "agent-facing description hides transport and generated-client details");

var definitions = Analyzer.GetToolDefinitions(typeof(ClickUpTool));
Check(definitions.Contains("get_catalog", StringComparison.Ordinal)
    && definitions.Contains("describe_operation", StringComparison.Ordinal)
    && definitions.Contains("execute_operation", StringComparison.Ordinal),
    "tool analyzer exposes the three-stage workflow");
Check(definitions.Contains("arguments", StringComparison.Ordinal) && definitions.Contains("object", StringComparison.OrdinalIgnoreCase),
    "execute arguments are advertised as a JSON object");
Check(!definitions.Contains("dispose", StringComparison.OrdinalIgnoreCase), "host lifecycle is not agent-facing");

var binderResult = API.CallMethod(typeof(ClickUpTool), "ExecuteOperation",
    "{\"operation\":\"workspace.chat.message.create\",\"arguments\":{\"workspace_id\":42,\"channel_id\":\"chan-1\",\"type\":\"message\",\"content\":\"Hello\"}}",
    tool);
Check(binderResult?.Contains("connection is not configured", StringComparison.OrdinalIgnoreCase) == true,
    "dispatcher passes a structured JsonElement to ExecuteOperation", binderResult);

var invalidBeforeConnection = tool.ExecuteOperation("workspace.chat.message.create", Json("{\"workspace_id\":42,\"channel_id\":\"chan-1\"}"));
Check(invalidBeforeConnection.StartsWith("Error: invalid arguments", StringComparison.Ordinal), "arguments are validated before connection use");
Check(tool.ExecuteOperation("https://api.clickup.com/api/v2/team", Json("{}"))
    .Contains("not in the catalog", StringComparison.OrdinalIgnoreCase), "arbitrary URLs are rejected");

var nullableUnionOperation = new ClickUpOperationDescriptor
{
    Id = "test.nullable_union",
    RequestBody = new ClickUpRequestBodyDescriptor
    {
        Required = true,
        ContentType = "application/json",
        Schema = Json("""{"type":"object","properties":{"value":{"type":["string","null"]},"fallback":{"anyOf":[{"type":"integer"},{"type":"null"}]}},"required":["value","fallback"]}""")
    }
};
var nullableUnionContract = OperationContract.Create(nullableUnionOperation);
Check(ClickUpRequestExecutor.Validate(Json("""{"value":null,"fallback":null}"""), nullableUnionContract) is null,
    "OpenAPI nullable union fields accept JSON null");
Check(ClickUpRequestExecutor.Validate(Json("""{"value":false,"fallback":1}"""), nullableUnionContract)
        ?.Contains("string or null", StringComparison.OrdinalIgnoreCase) == true,
    "OpenAPI union fields reject values outside their declared types");

var handler = new RecordingHandler();
using var configuredHttp = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
using var configuredTool = new ClickUpTool("test-token", configuredHttp);

var workspacesResult = configuredTool.ExecuteOperation("workspace.list_workspaces", Json("{}"));
Check(workspacesResult.Contains("teams", StringComparison.Ordinal), "workspace list returns JSON response");
Check(handler.Requests[0].Method == HttpMethod.Get
    && handler.Requests[0].Uri == "https://api.clickup.com/api/v2/team", "catalog determines the fixed method and URL", handler.Requests[0].Uri);
Check(handler.Requests[0].Authorization == "test-token", "Kiota adapter authenticates the request without exposing the token");

var createResult = configuredTool.ExecuteOperation("workspace.chat.message.create",
    Json("{\"workspace_id\":42,\"channel_id\":\"chan/1\",\"type\":\"message\",\"content\":\"Hello ClickUp\",\"followers\":[\"u1\"]}"));
var createRequest = handler.Requests[1];
Check(createResult.Contains("ok", StringComparison.Ordinal), "chat create returns JSON response");
Check(createRequest.Method == HttpMethod.Post
    && createRequest.Uri == "https://api.clickup.com/api/v3/workspaces/42/chat/channels/chan%2F1/messages",
    "path arguments are escaped and inserted into the catalog URL", createRequest.Uri);
using (var sentBody = JsonDocument.Parse(createRequest.Body!))
{
    Check(sentBody.RootElement.GetProperty("content").GetString() == "Hello ClickUp"
        && sentBody.RootElement.GetProperty("followers").GetArrayLength() == 1,
        "flattened arguments become the exact JSON request body");
    Check(!sentBody.RootElement.TryGetProperty("workspace_id", out _), "path fields are not copied into the request body");
}

var queryResult = configuredTool.ExecuteOperation("workspace.list.task.list",
    Json("{\"list_id\":123,\"archived\":true,\"page\":2,\"statuses\":[\"open\",\"review\"]}"));
Check(!queryResult.StartsWith("Error:", StringComparison.Ordinal), "valid list-task arguments reach request execution", queryResult);
var queryRequest = handler.Requests[2];
Check(queryRequest.Uri.Contains("archived=true", StringComparison.Ordinal)
    && queryRequest.Uri.Contains("page=2", StringComparison.Ordinal)
    && queryRequest.Uri.Contains("statuses=open", StringComparison.Ordinal)
    && queryRequest.Uri.Contains("statuses=review", StringComparison.Ordinal),
    "query arrays and primitive values follow their OpenAPI names", queryRequest.Uri);

var uploadRoot = Path.Combine(Path.GetTempPath(), "clickup-tool-upload-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(uploadRoot);
try
{
    var uploadFile = Path.Combine(uploadRoot, "proof.txt");
    File.WriteAllText(uploadFile, "attachment payload");
    var uploadHandler = new RecordingHandler();
    using var uploadHttp = new HttpClient(uploadHandler) { Timeout = TimeSpan.FromSeconds(10) };
    using var uploadTool = new ClickUpTool(
        "test-token",
        uploadHttp,
        resolveFilePath: path => path == "/proof.txt"
            ? uploadFile
            : throw new UnauthorizedAccessException("Test path is outside the workspace."));
    var uploadResult = uploadTool.ExecuteOperation("workspace.task.attachment.create",
        Json("""{"task_id":"task-1","file_paths":["/proof.txt"]}"""));
    var uploadRequest = uploadHandler.Requests[0];
    Check(!uploadResult.StartsWith("Error:", StringComparison.Ordinal)
        && uploadRequest.Method == HttpMethod.Post
        && uploadRequest.Uri == "https://api.clickup.com/api/v2/task/task-1/attachment"
        && uploadRequest.ContentType?.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase) == true
        && uploadRequest.Body?.Contains("attachment[]", StringComparison.Ordinal) == true
        && uploadRequest.Body.Contains("attachment payload", StringComparison.Ordinal),
        "v2 attachment upload reads workspace files into multipart form data",
        $"result={uploadResult}; content-type={uploadRequest.ContentType}; body={uploadRequest.Body}");

    var requestsBeforeRejectedPath = uploadHandler.Requests.Count;
    var rejectedPath = uploadTool.ExecuteOperation("workspace.task.attachment.create",
        Json("""{"task_id":"task-1","file_paths":["../outside.txt"]}"""));
    Check(rejectedPath.Contains("outside the allowed workspace", StringComparison.OrdinalIgnoreCase)
        && uploadHandler.Requests.Count == requestsBeforeRejectedPath,
        "attachment upload rejects paths outside the workspace");
}
finally
{
    Directory.Delete(uploadRoot, recursive: true);
}

var requestCount = handler.Requests.Count;
var enumError = configuredTool.ExecuteOperation("workspace.chat.message.create",
    Json("{\"workspace_id\":42,\"channel_id\":\"chan-1\",\"type\":\"invalid\",\"content\":\"Hello\"}"));
Check(enumError.Contains("must be one of", StringComparison.OrdinalIgnoreCase) && handler.Requests.Count == requestCount,
    "invalid enums are rejected before network execution");

// ClickUp returns identifiers as strings while its schemas type them as numbers: a value copied
// from a previous result must be accepted by the next operation.
var idHandler = new RecordingHandler();
using var idHttp = new HttpClient(idHandler) { Timeout = TimeSpan.FromSeconds(10) };
using var idTool = new ClickUpTool("test-token", idHttp);
var stringIdResult = idTool.ExecuteOperation("workspace.list.get", Json("""{"list_id":"1100350000258525"}"""));
Check(!stringIdResult.StartsWith("Error:", StringComparison.Ordinal)
    && idHandler.Requests.Count == 1
    && idHandler.Requests[0].Uri == "https://api.clickup.com/api/v2/list/1100350000258525",
    "numeric string identifiers are accepted for number path parameters", stringIdResult);

var integerStringResult = idTool.ExecuteOperation("workspace.chat.channel.list", Json("""{"workspace_id":"1100350000036505"}"""));
Check(!integerStringResult.StartsWith("Error:", StringComparison.Ordinal)
    && idHandler.Requests.Count == 2
    && idHandler.Requests[1].Uri.Contains("workspaces/1100350000036505/chat/channels", StringComparison.Ordinal),
    "numeric string identifiers are accepted for integer path parameters", integerStringResult);

var bodyNumberResult = idTool.ExecuteOperation("workspace.list.task.create",
    Json("""{"list_id":"1100350000258525","name":"Smoke","priority":"2"}"""));
Check(!bodyNumberResult.StartsWith("Error:", StringComparison.Ordinal)
    && idHandler.Requests.Count == 3
    && idHandler.Requests[2].Body?.Contains("\"priority\":2", StringComparison.Ordinal) == true
    && idHandler.Requests[2].Body?.Contains("\"priority\":\"2\"", StringComparison.Ordinal) == false,
    "numeric strings become JSON numbers in the request body", idHandler.Requests.Count > 2 ? idHandler.Requests[2].Body : bodyNumberResult);

var taskIdResult = idTool.ExecuteOperation("workspace.task.get", Json("""{"task_id":"z8rctf3d2p"}"""));
Check(!taskIdResult.StartsWith("Error:", StringComparison.Ordinal)
    && idHandler.Requests[3].Uri == "https://api.clickup.com/api/v2/task/z8rctf3d2p",
    "string-typed identifiers keep their string form", taskIdResult);

var nonNumericResult = idTool.ExecuteOperation("workspace.list.get", Json("""{"list_id":"not-a-number"}"""));
Check(nonNumericResult.Contains("must be number", StringComparison.OrdinalIgnoreCase)
    && nonNumericResult.Contains("without quotes", StringComparison.OrdinalIgnoreCase),
    "non-numeric strings are still rejected with actionable guidance", nonNumericResult);

var decimalStringResult = idTool.ExecuteOperation("workspace.chat.channel.list", Json("""{"workspace_id":"12.5"}"""));
Check(decimalStringResult.StartsWith("Error: invalid arguments", StringComparison.Ordinal),
    "a decimal is rejected for an integer-typed identifier", decimalStringResult);

// ── Connection configuration: the CLICKUP_API_TOKEN environment variable wins, the
// PersistentData/clickup.json file is the fallback. Both are host-side only — the token never
// reaches the agent-facing surface.
var savedToken = Environment.GetEnvironmentVariable(ClickUpConfig.TokenVariable);
var configPath = ClickUpConfig.ConfigFilePath;
var configDirectory = Path.GetDirectoryName(configPath)!;
try
{
    Environment.SetEnvironmentVariable(ClickUpConfig.TokenVariable, null);
    if (File.Exists(configPath)) File.Delete(configPath);
    ClickUpConfig.Reset();
    ClickUpConfig.EnsureLoaded();
    Check(!ClickUpConfig.IsConfigured, "no token in the environment or the file leaves ClickUp unconfigured",
        $"source={ClickUpConfig.Source}");

    using (var unconfiguredFromConfig = new ClickUpTool())
    {
        var notConfigured = unconfiguredFromConfig.ExecuteOperation("workspace.list_workspaces", Json("{}"));
        Check(notConfigured.Contains(ClickUpConfig.TokenVariable, StringComparison.Ordinal)
            && notConfigured.Contains(ClickUpConfig.ConfigRelativePath, StringComparison.Ordinal),
            "the not-configured error names both configuration channels", notConfigured);
    }

    Directory.CreateDirectory(configDirectory);
    File.WriteAllText(configPath, """{"accessToken":"  pk_from_file  "}""");
    ClickUpConfig.Reset();
    ClickUpConfig.EnsureLoaded();
    Check(ClickUpConfig.AccessToken == "pk_from_file" && ClickUpConfig.Source == ClickUpConfig.ConfigRelativePath,
        "PersistentData/clickup.json supplies the token when the environment has none",
        $"token={ClickUpConfig.AccessToken}, source={ClickUpConfig.Source}");

    Environment.SetEnvironmentVariable(ClickUpConfig.TokenVariable, "pk_from_environment");
    ClickUpConfig.Reset();
    ClickUpConfig.EnsureLoaded();
    Check(ClickUpConfig.AccessToken == "pk_from_environment"
        && ClickUpConfig.Source.Contains(ClickUpConfig.TokenVariable, StringComparison.Ordinal),
        "the environment variable wins over the file",
        $"token={ClickUpConfig.AccessToken}, source={ClickUpConfig.Source}");

    File.WriteAllText(configPath, "{ not json");
    Environment.SetEnvironmentVariable(ClickUpConfig.TokenVariable, null);
    ClickUpConfig.Reset();
    ClickUpConfig.EnsureLoaded();
    Check(!ClickUpConfig.IsConfigured, "an unreadable clickup.json leaves ClickUp in the actionable error path",
        $"source={ClickUpConfig.Source}");
}
finally
{
    Environment.SetEnvironmentVariable(ClickUpConfig.TokenVariable, savedToken);
    if (File.Exists(configPath)) File.Delete(configPath);
    if (Directory.Exists(configDirectory) && !Directory.EnumerateFileSystemEntries(configDirectory).Any())
        Directory.Delete(configDirectory);
    ClickUpConfig.Reset();
}

Console.WriteLine($"Catalog characters: {catalog.Length:N0} (roughly {catalog.Length / 4:N0} tokens)");
Console.WriteLine($"Initial tool-definition characters: {definitions.Length:N0} (roughly {definitions.Length / 4:N0} tokens)");
var largestDescription = operationDescriptionSizes.MaxBy(x => x.Length);
Console.WriteLine($"Operation descriptions: average {operationDescriptionSizes.Average(x => x.Length):N0} chars; largest {largestDescription.Id} = {largestDescription.Length:N0} chars (roughly {largestDescription.Length / 4:N0} tokens)");
var allDescriptionCharacters = operationDescriptionSizes.Sum(x => x.Length);
Console.WriteLine($"All operation descriptions: {allDescriptionCharacters:N0} chars (roughly {allDescriptionCharacters / 4:N0} tokens)");

if (failures.Count > 0)
{
    Console.Error.WriteLine($"{failures.Count} test(s) failed: {string.Join(", ", failures)}");
    return 1;
}

Console.WriteLine("All ClickUpTool tests passed.");
return 0;

internal sealed class RecordingHandler : HttpMessageHandler
{
    internal List<CapturedRequest> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var authorization = request.Headers.TryGetValues("Authorization", out var values) ? values.SingleOrDefault() : null;
        Requests.Add(new CapturedRequest(request.Method, request.RequestUri!.AbsoluteUri, authorization, request.Content?.Headers.ContentType?.ToString(), body));
        var responseBody = request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath.EndsWith("/team", StringComparison.Ordinal)
            ? "{\"teams\":[]}"
            : "{\"ok\":true}";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
        };
    }
}

internal sealed record CapturedRequest(HttpMethod Method, string Uri, string? Authorization, string? ContentType, string? Body);
