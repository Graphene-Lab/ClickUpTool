# ClickUpTool — TOOL_CHECKLIST Compliance

Checked 2026-12-13 against `AIOrchestrator/API/TOOL_CHECKLIST.md`. ClickUpTool is a network plugin that reads workspace-relative files only for ClickUp attachment upload.

## Release and layout

- OK — `ClickUpTool.csproj` uses the date-based `1.yy.MM.dd` package version.
- OK — `.github/workflows/publish.yml` publishes `Graphene.ClickUpTool`, and `.github/workflows/plugin-release.yml` publishes the host plugin zip on `v*` tags.
- OK — the local AIOrchestrator project is a sibling reference; standalone builds use `Graphene.AIOrchestrator`.
- OK — host packaging copies ClickUpTool and its unique ClickUp/Kiota dependencies without `AIOrchestrator.dll` or its dependency graph.
- N/A — the tool writes no persistent state; it only sends requests and reads explicitly supplied upload files.
- OK — runtime code does not use the process working directory; upload paths use `SandboxPath.Resolve` and the catalog is an embedded resource.

## Agent-facing descriptions

- OK — descriptions state ClickUp outcomes and the catalog/describe/execute flow without transport implementation details.
- OK — the three permanent method descriptions are compact; individual endpoint details are loaded on request.
- OK — methods describe what the agent can discover, inspect, or execute.
- OK — agent-facing descriptions use workspace-relative paths without mentioning a sandbox implementation.
- OK — attachment inputs explicitly require workspace-relative file paths.
- OK — every public method has summary, parameter, return, and actionable error documentation.
- OK — the class summary states the ClickUp competency and the required cross-method workflow on one documentation line.
- OK — parameter formats live in parameter documentation or generated operation schemas rather than being repeated in summaries.
- OK — each XML documentation instruction is a continuous source line.
- OK — generated JSON Schemas preserve accepted types, enums, limits, required fields, and operation-specific formats.
- OK — operation and argument parameters say to obtain values from `GetCatalog` and `DescribeOperation` first.
- OK — method references in XML documentation use natural C# names and are normalized by the analyzer.
- OK — runtime method references are produced with `Utility.ToSnakeCase(nameof(...))`.
- OK — every returned failure starts with `Error:` and tells the caller how to correct or escalate it; exception details remain in host logs.
- N/A — no dynamic `[[name]]` placeholders are used.

## Surface and file safety

- OK — only `GetCatalog`, `DescribeOperation`, and `ExecuteOperation` are agent-facing; construction, request execution, catalog loading, and disposal are internal or explicit-interface operations.
- OK — attachment files are resolved with `SandboxPath.Resolve`; no host path is returned to the agent.
- OK — the agent cannot supply credentials, host paths, HTTP methods, base URLs, or arbitrary endpoints.

## Code and conventions

- OK — the class and package are named `ClickUpTool` and `Graphene.ClickUpTool`.
- OK — `[ToolPurpose(ToolPurpose.TaskManagement)]` declares the project/task-management work; the taxonomy was extended in `API/ToolPurpose.cs` (next free bit) because no existing purpose described it.
- OK — all three agent operations are declared directly on the class; disposal is an explicit interface implementation.
- OK — every public operation logs entry and outcome or failure with `Log.LogStep`.
- OK — `ClickUpTool` derives from `BaseAgentTool` and implements `IFileTool` because attachment upload reads files.
- OK — `GenerateDocumentationFile=True`, and host packaging places `ClickUpTool.xml` beside the assembly.

## Standardized support

- N/A — upload sends file bytes and never describes or previews file content, so `FileManager.GetFileInfo` is not applicable.
- N/A — the tool creates and modifies no local files, so `GitSupport.Snapshot` is not applicable.
- N/A — the tool creates no local output path to return.
- N/A — the tool parses structured OpenAPI/JSON data rather than free-form LLM text.
- N/A — the tool generates no HTML or SVG.
- N/A — the tool performs no language detection.
- OK — every upload path is resolved with the shared `SandboxPath.Resolve` helper.

## Completion

- OK — this repository-root file records every TOOL_CHECKLIST item and is kept with the plugin.
