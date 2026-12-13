# ClickUpTool

ClickUpTool is an AIOrchestrator plugin for managing real ClickUp workspaces, tasks, lists, folders, comments, chat, docs, time entries, users, goals, webhooks, and related office resources.

It exposes ClickUp through a three-step agent workflow:

1. `get_catalog` returns a compact resource tree and operation paths.
2. `describe_operation` returns the exact JSON input schema for one selected operation.
3. `execute_operation` accepts that operation path and a structured JSON object.

This keeps the permanent tool definition small while retaining broad API coverage. The operation name chooses a fixed HTTP method and ClickUp URL from the embedded catalog; the agent cannot provide an arbitrary URL or method.

## Configuration

The tool needs a ClickUp personal token (`pk_...`) or an OAuth access token. Two host-side channels are supported; the token is never an agent-facing argument and is added only to requests for `api.clickup.com`.

**1. Environment variable (wins when both are set).** Set `CLICKUP_API_TOKEN` in the host process environment before AIOffice or AgentBridge starts.

For the current PowerShell session:

```powershell
$env:CLICKUP_API_TOKEN = "pk_your_token"
```

To persist it for future Windows processes:

```powershell
setx CLICKUP_API_TOKEN "pk_your_token"
```

Restart the host after using `setx`.

**2. Fallback file — for hosts you cannot start from a shell** (services, scheduled launches, remote installs), or when two hosts need different tokens:

```text
<host folder>/PersistentData/clickup.json

{ "accessToken": "pk_your_token" }
```

`PersistentData/` is excluded from every update, so the file survives upgrades. The environment variable still wins when both are present. A token added to either channel while the host runs is picked up by the next chat turn — no restart needed.

Resolve order: `CLICKUP_API_TOKEN` → `PersistentData/clickup.json` (`accessToken`, or the `apiToken` alias). When nothing is configured, `execute_operation` returns an error naming both channels instead of failing silently.

Keep the token in the host's secret configuration and never commit it. Prefer the file (or `$env:` in a launcher script) over `setx`, which stores the value in plain text in the registry and shares it with every process of the user.

## Agent flow example

Discover a branch:

```text
get_catalog({ "scope": "workspace.chat.message" })
```

Inspect one operation:

```text
describe_operation({ "operation": "workspace.chat.message.create" })
```

The description includes an `input_schema` and directly usable `example_arguments`. A send-message call then looks like:

```text
execute_operation({
  "operation": "workspace.chat.message.create",
  "arguments": {
    "workspace_id": 123,
    "channel_id": "channel-id",
    "type": "message",
    "content": "Project review starts at 14:00."
  }
})
```

Operation discovery is deterministic. `get_catalog` returns the exact operation paths, and `describe_operation` performs an exact case-insensitive lookup. No semantic search or model-generated endpoint name is required.

## Identifiers returned by ClickUp

ClickUp returns identifiers as JSON strings while its published schemas type them as numbers. `execute_operation` therefore accepts both forms for `number` and `integer` arguments: a numeric string is normalized to a JSON number before the request is built, so a value copied from one result can be passed straight into the next operation. Identifiers whose schema is a string (task ids such as `z8rctf3d2p`) are passed through unchanged, and a non-numeric string is still rejected with a message asking for the value without quotes.

## Coverage and prompt size

The generated catalog currently exposes 171 operations across 66 resource paths:

- 137 established v2 operations for task-board and workspace administration.
- 34 currently published v3 operations for Chat, Docs, ACLs, audit logs, and newer API areas.

ClickUp v3 is a partial API surface rather than a complete replacement for v2, so the tool uses both. Two published operations are deliberately excluded:

- v2 `GetAccessToken`, because credentials belong to host configuration rather than the agent surface.
- v3 `postEntityAttachment`, because ClickUp's current published schema contains a filename but no binary request field. V2 task attachment upload remains available through workspace-relative `file_paths`.

Measurements from `ClickUpTool.Tests` using the current generated catalog:

| Context supplied to the model | Characters | Approximate tokens |
| --- | ---: | ---: |
| Always-visible ClickUpTool definition (three ClickUp methods) | 2,817 | 704 |
| Complete compact catalog, when requested | 4,844 | 1,211 |
| One operation description, average | 1,361 | 340 |
| Largest operation description (`workspace.list.task.create`) | 9,907 | 2,476 |
| All detailed operation descriptions at once | 232,737 | 58,184 |

The normal cost is therefore about 704 initial tokens, followed by the catalog and only the selected operation schema when the agent needs them. Supplying every operation schema up front would consume roughly 58,000 tokens and is intentionally avoided.

## Catalog generation

The committed catalog is generated by a package-free .NET 10 console application from the normalized ClickUp OpenAPI files in the sibling `ClickUpAPI` repository:

```powershell
pwsh ./tools/generate-catalog.ps1
```

The source is `tools/ClickUp.CatalogGenerator/Program.cs`. It resolves local OpenAPI references, removes response-only fields from request schemas, combines path/query/body inputs, assigns stable semantic operation paths, rejects path collisions, and writes `Generated/ClickUpOperationCatalog.g.json` deterministically.

The OpenAPI descriptions are the source for operation metadata because they preserve endpoint summaries, parameter locations, required fields, and request schemas. The generated Kiota API remains the typed .NET client library; ClickUpTool uses its authenticated request adapter at runtime.

Regenerate the ClickUp API specifications and clients first when updating from ClickUp:

```powershell
pwsh ../ClickUpAPI/tools/generate-clients.ps1 -RefreshSpecs
pwsh ./tools/generate-catalog.ps1
```

Review both generated API and catalog changes before committing them. The official source descriptions are linked from the [ClickUpAPI README](https://github.com/Graphene-Lab/ClickUpApi#readme).

## Build and tests

```powershell
dotnet build ClickUpTool.csproj
dotnet run --project ClickUpTool.Tests/ClickUpTool.Tests.csproj
```

The tests inspect every operation description, verify structured `JsonElement` binding, exercise validation and URL construction, and execute requests against an in-memory HTTP handler. They do not call a real ClickUp workspace.

When the sibling projects are present, AIOffice and AgentBridge build and place the plugin plus its unique dependencies under `Tools/ClickUpTool`. For a standalone checkout, restore the published `Graphene.AIOrchestrator` and `Graphene.ClickUpApi` packages.
