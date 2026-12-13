using ClickUpAPI;
using Microsoft.Kiota.Http.HttpClientLibrary;
using System.Text.Json;

namespace AIOrchestrator.API;

/// <summary>Works with ClickUp workspaces, tasks, lists, folders, chat, docs, time entries, users, and related resources. Discover operation paths with GetCatalog, inspect one operation with DescribeOperation, then pass its documented arguments to ExecuteOperation.</summary>
[ToolPurpose(ToolPurpose.TaskManagement)]
public sealed class ClickUpTool : BaseAgentTool, IDisposable, IFileTool
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly HttpClientRequestAdapter? _requestAdapter;
    private readonly Func<string, string> _resolveFilePath;

    /// <summary>Creates the ClickUp tool using the connection configured by the host: the
    /// <c>CLICKUP_API_TOKEN</c> environment variable, or the fallback file
    /// <c>PersistentData/clickup.json</c> (see <see cref="ClickUpConfig"/>).</summary>
    public ClickUpTool()
    : this(
        ResolveConfiguredToken(),
        new HttpClient(),
        resolveFilePath: null,
        ownsHttpClient: true)
    {
    }

    /// <summary>Reads the host configuration and logs where the token came from — never the token
    /// itself. Called by the parameterless constructor the host uses to create tools.</summary>
    private static string? ResolveConfiguredToken()
    {
        ClickUpConfig.EnsureLoaded();
        if (ClickUpConfig.IsConfigured)
            Log.LogStep($"ClickUpTool: connection configured from {ClickUpConfig.Source}");
        else
            Log.LogStep($"ClickUpTool: not configured — set {ClickUpConfig.TokenVariable} or create {ClickUpConfig.ConfigFilePath}");
        return ClickUpConfig.AccessToken;
    }

    // Dependency-injection seam for tests and host-managed clients.
    internal ClickUpTool(
        string? accessToken,
        HttpClient httpClient,
        Func<string, string>? resolveFilePath = null)
        : this(accessToken, httpClient, resolveFilePath, ownsHttpClient: false)
    {
    }

    private ClickUpTool(
        string? accessToken,
        HttpClient httpClient,
        Func<string, string>? resolveFilePath,
        bool ownsHttpClient)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _ownsHttpClient = ownsHttpClient;
        _resolveFilePath = resolveFilePath ?? SandboxPath.Resolve;
        if (!string.IsNullOrWhiteSpace(accessToken))
            _requestAdapter = ClickUpClientFactory.CreateRequestAdapter(accessToken, httpClient);
    }

    void IDisposable.Dispose()
    {
        (_requestAdapter as IDisposable)?.Dispose();
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }

    /// <summary>Returns the compact ClickUp resource tree and its operation names. Use a scope to inspect one branch; input fields are intentionally omitted until DescribeOperation is called.</summary>
    /// <param name="scope">Optional resource path such as "workspace.task" or "workspace.chat". Omit it for the complete tree.</param>
    /// <returns>JSON containing matching resource paths and operation names, or an actionable Error: message.</returns>
    public string GetCatalog(string? scope = null)
    {
        Log.LogStep($"ClickUpTool.GetCatalog: scope='{scope ?? "all"}'");
        try
        {
            var result = ClickUpOperationCatalog.RenderCatalog(scope);
            Log.LogStep($"ClickUpTool.GetCatalog: returned {result.Length} characters");
            return result;
        }
        catch (Exception ex)
        {
            Log.LogStep($"ClickUpTool.GetCatalog: failed — {ex.GetType().Name}: {ex.Message}");
            return "Error: the ClickUp catalog could not be read. Try again; if the problem continues, ask the host administrator to reinstall the ClickUp tool.";
        }
    }

    /// <summary>Returns the exact JSON input schema and an argument example for one operation. Call GetCatalog first when the operation path is unknown.</summary>
    /// <param name="operation">Complete operation path returned by GetCatalog, such as "workspace.chat.message.create".</param>
    /// <returns>JSON describing accepted arguments and required fields, a scoped operation list when given a resource path, or an actionable Error: message.</returns>
    public string DescribeOperation(string operation)
    {
        Log.LogStep($"ClickUpTool.DescribeOperation: operation='{operation}'");
        if (string.IsNullOrWhiteSpace(operation))
            return $"Error: operation is empty. Call {Utility.ToSnakeCase(nameof(GetCatalog))}() and choose a complete resource.action path.";
        try
        {
            var result = ClickUpOperationCatalog.Describe(operation);
            Log.LogStep($"ClickUpTool.DescribeOperation: returned {result.Length} characters");
            return result;
        }
        catch (Exception ex)
        {
            Log.LogStep($"ClickUpTool.DescribeOperation: failed — {ex.GetType().Name}: {ex.Message}");
            return $"Error: operation details could not be read. Call {Utility.ToSnakeCase(nameof(GetCatalog))}() and retry with a listed operation.";
        }
    }

    /// <summary>Executes one ClickUp operation after its input has been obtained from DescribeOperation.</summary>
    /// <param name="operation">Complete operation path returned by GetCatalog.</param>
    /// <param name="arguments">JSON object matching the input_schema returned by DescribeOperation for this operation.</param>
    /// <returns>The ClickUp result as JSON, or an actionable Error: message when validation, connection, or execution fails.</returns>
    public string ExecuteOperation(string operation, JsonElement arguments)
    {
        Log.LogStep($"ClickUpTool.ExecuteOperation: operation='{operation}'");
        if (string.IsNullOrWhiteSpace(operation))
            return $"Error: operation is empty. Call {Utility.ToSnakeCase(nameof(GetCatalog))}() and choose a complete resource.action path.";

        var descriptor = ClickUpOperationCatalog.Find(operation);
        if (descriptor is null)
            return ClickUpOperationCatalog.UnknownOperation(operation);
        if (arguments.ValueKind != JsonValueKind.Object)
            return $"Error: arguments must be one JSON object. Call {Utility.ToSnakeCase(nameof(DescribeOperation))}(\"{descriptor.Id}\") and use its input_schema.";

        try
        {
            var contract = OperationContract.Create(descriptor);
            var normalizedArguments = ClickUpRequestExecutor.Normalize(arguments, contract);
            var validationError = ClickUpRequestExecutor.Validate(normalizedArguments, contract);
            if (validationError is not null)
                return $"Error: invalid arguments for '{descriptor.Id}': {validationError} Call {Utility.ToSnakeCase(nameof(DescribeOperation))}(\"{descriptor.Id}\") for the exact input schema.";
            if (_requestAdapter is null)
                return $"Error: the ClickUp connection is not configured. Set the {ClickUpConfig.TokenVariable} environment variable before the host starts, or create {ClickUpConfig.ConfigRelativePath} containing {{\"accessToken\": \"pk_...\"}} in the host folder, then try again.";

            var result = ClickUpRequestExecutor.ExecuteAsync(
                descriptor, contract, normalizedArguments, _requestAdapter, _httpClient, _resolveFilePath).GetAwaiter().GetResult();
            Log.LogStep(result.StartsWith("Error:", StringComparison.Ordinal)
                ? $"ClickUpTool.ExecuteOperation: '{descriptor.Id}' returned an error"
                : $"ClickUpTool.ExecuteOperation: '{descriptor.Id}' completed");
            return result;
        }
        catch (UnauthorizedAccessException)
        {
            Log.LogStep($"ClickUpTool.ExecuteOperation: '{descriptor.Id}' rejected a file path outside the workspace");
            return "Error: a file path is outside the allowed workspace. Use a path returned by a file tool or supplied by the user.";
        }
        catch (FileNotFoundException ex)
        {
            Log.LogStep($"ClickUpTool.ExecuteOperation: '{descriptor.Id}' file missing — {ex.FileName}");
            return "Error: an upload file was not found. Check file_paths and use existing files returned by a file tool or supplied by the user.";
        }
        catch (TaskCanceledException)
        {
            Log.LogStep($"ClickUpTool.ExecuteOperation: '{descriptor.Id}' timed out");
            return "Error: ClickUp did not respond before the request timed out. Retry the operation; for list operations, request a smaller page when a limit is available.";
        }
        catch (Exception ex)
        {
            Log.LogStep($"ClickUpTool.ExecuteOperation: '{descriptor.Id}' failed — {ex.GetType().Name}: {ex.Message}");
            return $"Error: ClickUp operation '{descriptor.Id}' failed. Check its arguments with {Utility.ToSnakeCase(nameof(DescribeOperation))}() and retry; if the problem continues, ask the host administrator to check the ClickUp connection.";
        }
    }
}
