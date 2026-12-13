using System.Text.Json;

namespace AIOrchestrator.API;

/// <summary>
/// Connection settings for the ClickUp account the tool drives. Never supplied by the agent —
/// resolved from the environment variable <c>CLICKUP_API_TOKEN</c> or, as a fallback, from
/// <c>PersistentData/clickup.json</c> in the host's base directory (the folder no update touches).
/// The environment variable wins when both are set, because it is the explicit per-process
/// override used by CI and by shells that already export it.
/// </summary>
internal static class ClickUpConfig
{
    /// <summary>Environment variable holding the ClickUp personal token or OAuth access token.</summary>
    internal const string TokenVariable = "CLICKUP_API_TOKEN";

    /// <summary>Fallback file, relative to the host folder — the path shown to the user.</summary>
    internal const string ConfigRelativePath = "PersistentData/clickup.json";

    /// <summary>Absolute fallback file: <c>&lt;host folder&gt;/PersistentData/clickup.json</c>.</summary>
    internal static string ConfigFilePath => Path.Combine(AppContext.BaseDirectory, "PersistentData", "clickup.json");

    /// <summary>The resolved token, or null when ClickUp is not configured.</summary>
    public static string? AccessToken { get; private set; }

    /// <summary>Where the token came from — safe to log, unlike the token itself.</summary>
    public static string Source { get; private set; } = "none";

    private static bool _loaded;

    /// <summary>
    /// Resolves the token. A found value is cached for the process; while nothing is configured the
    /// lookup is repeated, so a token added to the environment or to the file is picked up by the
    /// next chat turn without restarting the host (tool instances are created per turn).
    /// </summary>
    public static void EnsureLoaded()
    {
        if (_loaded && AccessToken is not null) return;
        _loaded = true;

        var fromEnvironment = Environment.GetEnvironmentVariable(TokenVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            AccessToken = fromEnvironment.Trim();
            Source = $"environment variable {TokenVariable}";
            return;
        }

        AccessToken = null;
        Source = "none";

        try
        {
            var file = ConfigFilePath;
            if (!File.Exists(file)) return;

            using var document = JsonDocument.Parse(File.ReadAllText(file));
            if (document.RootElement.ValueKind != JsonValueKind.Object) return;

            var token = ReadString(document.RootElement, "accessToken") ?? ReadString(document.RootElement, "apiToken");
            if (string.IsNullOrWhiteSpace(token)) return;

            AccessToken = token.Trim();
            Source = ConfigRelativePath;
        }
        catch
        {
            // Best effort, like the ERP/Odoo connectors: an unreadable file leaves ClickUp
            // unconfigured, and the tool returns the actionable "not configured" error instead of
            // failing while the host loads the plugin.
        }
    }

    private static string? ReadString(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>True when a token is available.</summary>
    public static bool IsConfigured => !string.IsNullOrWhiteSpace(AccessToken);

    /// <summary>Test seam: forget the cached token so the next <see cref="EnsureLoaded"/> re-resolves it.</summary>
    internal static void Reset()
    {
        _loaded = false;
        AccessToken = null;
        Source = "none";
    }
}
