# AI Agents, Tools, MCP & Durable Approvals

`Kern.AI` adds opinionated, multi-node AI agent orchestration on top of `Microsoft.Extensions.AI`, `Microsoft.Agents.AI` core, `ModelContextProtocol.Core`, `Kern.Jobs.Workflows`, and `Kern.Realtime`. Agent session state is persisted in PostgreSQL (`PostgresAgentSessionStore`) with optimistic concurrency control, or in memory (`InMemoryAgentSessionStore`) for tests and zero-config local development.

## Architecture (Option B)

Kern adopts the lean Option B stack — reusing official .NET AI libraries directly and bridging durable execution onto Kern's existing PostgreSQL workflow engine:

| Package / Subsystem | Role |
| --- | --- |
| `Microsoft.Extensions.AI` (`11.1.0`) | Unified `IChatClient`, `IEmbeddingGenerator<string, Embedding<float>>`, `AITool`, `AIFunctionFactory`, `ApprovalRequiredAIFunction`, `ToolApprovalRequestContent`/`ToolApprovalResponseContent`, and hosted tools. |
| `Microsoft.Agents.AI` (`1.29.0` core) | `AIAgent` abstraction and serializable `AgentSession` state. |
| `ModelContextProtocol.Core` (`2.5.0`) | Official MCP C# SDK client transports (`HttpClientTransport`, `StdioClientTransport`, custom `IClientTransport`) and `McpClientTool` discovery. |
| `Kern.Jobs.Workflows` | Replay-journaled, multi-node durable execution and human-in-the-loop approval waits via `WorkflowRun.RunAgentAsync`. |
| `Kern.Realtime` | Optional streaming deltas (`"agent.delta"`) and approval notifications (`"agent.approval_required"`) over SignalR channels. |

**Why `Microsoft.Agents.AI.Workflows` is skipped:** Kern already provides a durable, PostgreSQL replay-journaled workflow engine (`Kern.Jobs.Workflows`) with fenced leases, deduplicated wake-ups, and external wait tokens. Adding `Microsoft.Agents.AI.Workflows` would introduce a competing workflow runtime with a separate execution model. Kern also avoids custom LLM or MCP clients (Rules 5 and 8).

## Wiring in `Bootstrap/AppOptions.cs`

Register `KernAIPackage` in `options.Packages` so validation, services, and AI inspection CLI commands (`ai:agents`, `ai:tools`, `ai:sessions`) are wired uniformly with the rest of Kern:

```csharp
using Kern.AI;
using Kern.AI.Tools;
using Kern.Core;
using Kern.Jobs;
using Kern.Realtime;

string? databaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL");

KernOptions options = new();

options.Packages.Add(new KernAIPackage(ai =>
{
    ai.PostgresConnectionString = databaseUrl;
    ai.MaxApprovalRounds = 8;
    ai.DefaultApprovalTimeout = TimeSpan.FromHours(24);
    ai.ChatClientFactory = sp => ResolveChatClient(sp);
    ai.EmbeddingGeneratorFactory = sp => ResolveEmbeddingGenerator(sp);

    ai.RegisterAgent("assistant", sp => CreateAssistantAgent(sp));

    ai.AddMcpServer("docs", server =>
    {
        server.Endpoint = new Uri("https://mcp.example.com/mcp");
        server.AllowTools("search_docs");
        server.RequireApproval = true;
    });
}));
```

If you wire subsystems manually instead of using `IKernPackage`, call `services.AddKernAI(...)` inside `ConfigureServices` and `options.AddKernAICommands()` on `KernOptions`:

```csharp
KernOptions options = new()
{
    ConfigureServices = services =>
    {
        services.AddKernAI(ai =>
        {
            ai.PostgresConnectionString = databaseUrl;
            ai.ChatClientFactory = sp => ResolveChatClient(sp);
            ai.RegisterAgent("assistant", sp => CreateAssistantAgent(sp));
        });
    },
};

options.AddKernAICommands();
```

When `PostgresConnectionString` is set, `KernAIPackage` / `AddKernAI` registers `PostgresAgentSessionStore` as the `IAgentSessionStore` singleton. When it is `null`, it registers `InMemoryAgentSessionStore` for tests and zero-config local development.

### `KernAIOptions`

| Property | Type | Default | Description |
| --- | --- | --- | --- |
| `PostgresConnectionString` | `string?` | `null` | PostgreSQL connection string for `PostgresAgentSessionStore`. When `null`, uses `InMemoryAgentSessionStore`. |
| `MaxApprovalRounds` | `int` | `8` | Default cap on human-in-the-loop tool approval rounds per agent run. |
| `DefaultApprovalTimeout` | `TimeSpan` | `24h` (`TimeSpan.FromHours(24)`) | Default timeout for waiting on pending tool approval batches. |
| `ChatClientFactory` | `Func<IServiceProvider, IChatClient>?` | `null` | Optional factory registering the application's `IChatClient`. |
| `EmbeddingGeneratorFactory` | `Func<IServiceProvider, IEmbeddingGenerator<string, Embedding<float>>>?` | `null` | Optional factory registering the application's `IEmbeddingGenerator<string, Embedding<float>>`. |
| `Agents` | `IList<KernAgentRegistration>` | `[]` | Named agent registrations added via `RegisterAgent(name, factory)`. |
| `McpServers` | `IList<KernMcpServerOptions>` | `[]` | MCP server configurations added via `AddMcpServer(name, configure)`. |

Use `IKernAgentRegistry` (`RegisteredAgents`, `GetRequiredAgent(name, services)`) to inspect or resolve registered agents without reflection scanning.

## Built-In Framework Tools (`KernFrameworkTools`)

`Kern.AI` ships 10 built-in framework tools spanning **routing**, **queues**, **workflows**, and **realtime**. Each tool is described by `KernBuiltInToolDescriptor` (`Name`, `Subsystem`, `IsMutation`, `RequiresApprovalByDefault`, `Description`).

### `KernFrameworkToolOptions`

| Property | Type | Default | Description |
| --- | --- | --- | --- |
| `IncludeRouting` | `bool` | `true` | Exposes read-only routing inspection tools. |
| `IncludeQueues` | `bool` | `true` | Exposes queue inspection tools (and queue mutation tools when `IncludeMutations` is enabled). |
| `IncludeWorkflows` | `bool` | `true` | Exposes workflow inspection tools (and workflow mutation tools when `IncludeMutations` is enabled). |
| `IncludeRealtime` | `bool` | `true` | Exposes realtime channel inspection tools (and publish tools when `IncludeMutations` is enabled). |
| `IncludeMutations` | `bool` | `false` | Opt-in switch for state-changing tools across queues, workflows, and realtime. |
| `RequireApprovalForMutations` | `bool` | `true` | Wraps mutation tools in `ApprovalRequiredAIFunction` so agents must pause for approval before executing them. |

### Safe Defaults & Redaction

- **Read-only by default:** `IncludeMutations` defaults to `false`; agents can inspect framework state without mutating jobs, workflows, or realtime channels. Use `KernFrameworkTools.CreateReadOnly(sp)` as a shorthand for `CreateAll(sp, new KernFrameworkToolOptions { IncludeMutations = false })`.
- **Approval-gated mutations:** When `IncludeMutations` is `true`, `RequireApprovalForMutations` defaults to `true`, gating mutations behind human-in-the-loop approval via `ApprovalRequiredAIFunction`. Under `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`, wrap direct `new ApprovalRequiredAIFunction(...)` calls in `#pragma warning disable MEAI001` / `#pragma warning restore MEAI001`:

```csharp
#pragma warning disable MEAI001
AITool completeTask = new ApprovalRequiredAIFunction(
    AIFunctionFactory.Create(CompleteTaskAsync, name: "complete_task", description: "Completes a task."));
#pragma warning restore MEAI001
```

- **Secret and payload redaction:** Framework tools return metadata only (IDs, names, statuses, counts, timestamps, route patterns, channel registrations) and omit raw job payloads, workflow inputs/outputs/tokens, connection strings, headers, and secrets (Rule 14).

| Tool Name | Subsystem | Mutation | Approval Default | Purpose |
| --- | --- | --- | --- | --- |
| `kern_list_routes` | Routing | No | No | Lists registered route patterns, HTTP methods, and endpoint names. |
| `kern_queue_status` | Queues | No | No | Returns queue size counts (`waiting`, `delayed`, `reserved`, `failed`). |
| `kern_queue_failed` | Queues | No | No | Lists failed job metadata without raw payload JSON or exception messages. |
| `kern_queue_retry_failed` | Queues | Yes | Yes | Re-enqueues one failed job or all failed jobs. |
| `kern_workflow_list` | Workflows | No | No | Lists workflow run summaries with strict status validation. |
| `kern_workflow_status` | Workflows | No | No | Returns workflow run, step, and token metadata without raw payloads or token IDs. |
| `kern_workflow_cancel` | Workflows | Yes | Yes | Cancels a workflow run by ID. |
| `kern_realtime_channels` | Realtime | No | No | Lists registered SignalR channel patterns and anonymity flags. |
| `kern_realtime_invalidate` | Realtime | Yes | Yes | Broadcasts an invalidation event on a registered realtime channel. |
| `kern_realtime_broadcast` | Realtime | Yes | Yes | Broadcasts a validated JSON event on a registered realtime channel. |

Run `ai:tools` in the CLI to inspect the exact active tool catalog, subsystems, mutation flags, and approval requirements.

## Hosted Tools (`KernHostedTools`)

For provider-hosted tools, use `Microsoft.Extensions.AI`'s built-in hosted tool types directly without rename wrappers (Rule 8):

- `HostedWebSearchTool` — provider-managed web search
- `HostedCodeInterpreterTool` — provider-managed code execution
- `HostedFileSearchTool` — provider-managed file search / retrieval

For remote MCP hosted tools, use `KernHostedTools.CreateRemoteMcpTool(...)` so server configuration and endpoints are validated before being passed to a model provider.

## MCP Client Integration

Register external MCP servers with `AddMcpServer(name, configure)` and connect at runtime through `IKernMcpToolProvider` (`RegisteredServers`, `ConnectAsync(serverName, cancellationToken)`), which returns an `IAsyncDisposable` `KernMcpToolSession` (`ServerName`, `Client`, `Tools`).

### `KernMcpServerOptions`

| Property | Type | Default | Description |
| --- | --- | --- | --- |
| `Name` | `string` | `""` | Unique logical name for the MCP server. |
| `Endpoint` | `Uri?` | `null` | Streamable HTTP MCP endpoint (multi-node safe default, backed by `IHttpClientFactory` — never `new HttpClient()`). |
| `Command` | `string?` | `null` | Executable path/name for stdio-based local MCP servers. |
| `Arguments` | `IList<string>` | `[]` | Command-line arguments passed to stdio MCP servers. |
| `TransportFactory` | `Func<IServiceProvider, IClientTransport>?` | `null` | Optional custom transport factory (for example, an in-process `StreamClientTransport` in tests). |
| `Headers` | `IDictionary<string, string>` | `{}` | Case-insensitive HTTP headers for Streamable HTTP requests. Values are treated as secrets and never logged or printed. |
| `RequireApproval` | `bool` | `true` | Wraps discovered remote tools in `ApprovalRequiredAIFunction` unless listed in `AutoApprovedTools`. |
| `AllowedTools` | `ISet<string>?` | `null` | Optional fail-closed allowlist of remote tool names exposed to agents. |
| `AutoApprovedTools` | `ISet<string>` | `{}` | Case-sensitive (`StringComparer.Ordinal`) tool names exempted from approval wrapping when `RequireApproval` is `true`. |

### Security Defaults

- **Fail-closed tool filtering:** Setting `AllowedTools` exposes only explicitly named remote tools; any unlisted tool discovered from the server is excluded.
- **Approval required by default:** `RequireApproval` defaults to `true`, protecting agents from automatically invoking untrusted remote tools. Exempt individual read-only tools explicitly via `AutoApprovedTools`.
- **Secret header hygiene:** `Headers` values are sent strictly to the configured `Endpoint` via `IHttpClientFactory` and are never emitted in logs, diagnostics, exceptions, or `ai:tools` output (`KernMcpServerDescriptor` exposes only `Name`, `TransportKind`, `RequireApproval`, and `AllowedToolCount`).

## Durable Replay-Journaled Agent Approval Workflows

Add `using Kern.AI.Workflows;` to bring the `WorkflowRun.RunAgentAsync` extension method into scope. It runs an `AIAgent` inside a durable `Kern.Jobs.Workflows` handler, persisting session state between turns and suspending cleanly with zero held worker threads when tool approvals are required:

```csharp
using Kern.AI;
using Kern.AI.Workflows;

KernAgentRunResult result = await run.RunAgentAsync(
    services,
    "assistant",
    prompt,
    new KernAgentRunOptions
    {
        SessionId = $"task:{workflow.TaskId}",
        StepPrefix = "agent",
        StreamChannel = $"workflows:{run.RunId}",
        ApprovalTimeout = TimeSpan.FromHours(12),
        MaxApprovalRounds = 4,
        OnApprovalRequired = (tokenId, approvals, ct) =>
            NotifyApproversAsync(workflow.TaskId, tokenId, approvals, ct),
    },
    cancellationToken);
```

### `KernAgentRunOptions` & `KernAgentRunResult`

| Option | Type | Default | Description |
| --- | --- | --- | --- |
| `SessionId` | `string?` | `null` | Session key persisted in `IAgentSessionStore`. |
| `StepPrefix` | `string` | `"agent"` | Prefix for deterministic replay journal step keys. |
| `StreamChannel` | `string?` | `null` | Optional `Kern.Realtime` channel receiving streaming agent events. |
| `ApprovalTimeout` | `TimeSpan?` | `null` | Overrides `KernAIOptions.DefaultApprovalTimeout` for each approval wait step. |
| `MaxApprovalRounds` | `int?` | `null` | Overrides `KernAIOptions.MaxApprovalRounds` to cap tool approval loops. |
| `AdditionalTools` | `IList<AITool>?` | `null` | Per-run tools appended to the agent invocation. |
| `OnApprovalRequired` | `Func<string, IReadOnlyList<PendingToolApproval>, CancellationToken, Task>?` | `null` | Callback invoked after the workflow suspends on a batch of pending approvals. |

`RunAgentAsync` returns `KernAgentRunResult` (`SessionId`, `FinalText`, `ApprovalRoundsUsed`, `SessionVersion`).

### Approval Batches, Polling & Real-Time Events

1. When the model returns one or more `ToolApprovalRequestContent` items, they are converted into a batch of `PendingToolApproval` records (`RequestId`, `CallId`, `FunctionName`, `ArgumentsJson`).
2. If `StreamChannel` is set, text chunks publish as `"agent.delta"` and approval pauses publish as `"agent.approval_required"`.
3. The workflow suspends on a wait token until an external caller resolves it with `AgentApprovalBatchDecision` (decorated with `[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]`):

```csharp
AgentApprovalBatchDecision decision = new(
    Decisions:
    [
        new ToolApprovalDecision(RequestId: request.RequestId, Approved: true, Reason: "Verified"),
    ]);
```

4. **Reading `RequestId` from polling endpoints:** When building a polling endpoint (instead of relying solely on SignalR `"agent.approval_required"` events), either persist the `tokenId` and `IReadOnlyList<PendingToolApproval>` inside `KernAgentRunOptions.OnApprovalRequired`, or read the preceding `{StepPrefix}.turn.{n}` step's `OutputJson` (camelCase JSON) from `WorkflowRunDetails.Steps` and inspect its `pendingApprovals` array (`requestId`, `callId`, `functionName`, `argumentsJson`). The matching wait token is stored on the `{StepPrefix}.approval.{n}` entry in `WorkflowRunDetails.Tokens`.
5. **Approval-turn behavior in custom `IChatClient`s:** On turn 1 after approval or rejection, `FunctionInvokingChatClient` executes (or rejects) the tool call and calls the inner `IChatClient.GetStreamingResponseAsync` with a `FunctionResultContent` message — **not** the raw `ToolApprovalResponseContent`. Custom `IChatClient` implementations (like `samples/Kern.Playground/Services/PlaygroundTaskChatClient.cs`) should inspect `FunctionResultContent` items after the last user prompt rather than looking for `ToolApprovalResponseContent`.
6. Upon resumption, `RunAgentAsync` replays completed steps from the workflow journal, submits the approval responses, saves the updated `AgentSession` with optimistic `version` CAS, and repeats up to `MaxApprovalRounds`.

## Multi-Node PostgreSQL Session Store

`PostgresAgentSessionStore` persists serialized `AgentSession` JSON in PostgreSQL with optimistic concurrency control across stateless web and worker nodes:

- **Lock-free DDL fast-path:** `PostgresAgentSessionSchema.EnsureAsync` checks `to_regclass('kern_agent_sessions') IS NOT NULL AND to_regclass('ix_kern_agent_sessions_agent_updated') IS NOT NULL` *before* opening a transaction to avoid DDL `ShareLock` deadlocks under concurrent DML. Only when missing does it open a transaction, acquire `SELECT pg_advisory_xact_lock(739182647);` (distinct from queue lock `739182645` and workflow lock `739182646`), re-check `to_regclass(...)`, and create the table and index.
- **Optimistic `version` CAS:**
  - `expectedVersion == 0` performs `INSERT ... VALUES (..., 1, ...) ON CONFLICT (session_id) DO NOTHING RETURNING version`.
  - `expectedVersion > 0` performs `UPDATE ... SET version = version + 1, ... WHERE session_id = @id AND version = @expected RETURNING version`.
  - When zero rows are returned, the store reads the current `version` (`0` if missing/deleted) and returns `new AgentSessionSaveResult(Saved: false, Version: existingVersion, Conflict: true)`.
- **Authoritative database clock:** Production writes use PostgreSQL `now()` so clock skew across nodes never orders sessions incorrectly. Tests can pass `useClientClock: true` to substitute an injected `TimeProvider`.
- **Metadata-only listings:** `ListAsync` selects only `session_id, agent_name, version, created_at, updated_at` ordered by `(updated_at DESC, session_id ASC)` — it never reads the `state` column (Rule 14).
- **Connection validation:** The constructor validates `connectionString` with `KernPostgresValidator.Validate` so malformed connection strings never leak keys or passwords.

### Schema (`kern_agent_sessions`)

| Table / Index | Definition |
| --- | --- |
| `kern_agent_sessions` | `session_id text PRIMARY KEY`, `agent_name text NOT NULL`, `state json NOT NULL` (preserves key order for `System.Text.Json` `$type` metadata), `version integer NOT NULL DEFAULT 0 CHECK (version >= 0)`, `created_at timestamptz NOT NULL`, `updated_at timestamptz NOT NULL` with `fillfactor = 80`, `autovacuum_vacuum_scale_factor = 0.01`, `autovacuum_analyze_scale_factor = 0.01` |
| `ix_kern_agent_sessions_agent_updated` | `ON kern_agent_sessions (agent_name, updated_at DESC)` |

## CLI Commands

Registering `KernAIPackage` (or calling `options.AddKernAICommands()` manually) adds three `IKernCommand` inspection commands:

| Command | Description |
| --- | --- |
| `ai:agents` | Lists registered agents from `IKernAgentRegistry` and configured MCP server descriptors (excluding secret header values and credentials). |
| `ai:tools` | Lists built-in `KernFrameworkTools` descriptors (subsystem, mutation flag, approval default, description). |
| `ai:sessions` | Lists session summaries from `IAgentSessionStore` (IDs, agent names, versions, and timestamps — never raw `state` JSON). |

```bash
dotnet run --project samples/Kern.Playground -- ai:agents
dotnet run --project samples/Kern.Playground -- ai:tools
dotnet run --project samples/Kern.Playground -- ai:sessions
```

## Testing

Keep AI tests deterministic and offline with no real LLM API calls:

- **`Kern.AI.Testing.ScriptedChatClient`:** Queue scripted turns with `EnqueueText(string text)`, `EnqueueResponse(ChatResponse response)`, or `EnqueueResponse(Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse> factory)` (for text deltas, tool calls, and approval batches), and inspect invocations via `CallCount` and `RecordedCalls`. `GetStreamingResponseAsync` replays the dequeued `ChatResponse` via `ToChatResponseUpdates()`.
- **`InMemoryAgentSessionStore`:** Leave `PostgresConnectionString` as `null` for fast unit tests against an in-memory CAS store backed by `TimeProvider` (`FakeTimeProvider`).
- **PostgreSQL contract tests:** Use `KernPostgresTestDatabase` (one isolated database per test process) with `useClientClock: true` to verify `PostgresAgentSessionStore` schema bootstrap, concurrent CAS conflicts, `ListAsync` metadata isolation, and deletion behavior.

## Reference Example: `Kern.Playground` Task Assistant

`samples/Kern.Playground` wires a complete Inertia React Task Assistant (`playground.task-assistant`) using `WorkflowRun.RunAgentAsync`, SignalR streaming over `/_kern/realtime`, and human-in-the-loop tool approvals:

| Route | Purpose |
| --- | --- |
| `GET /assistant` | Renders Inertia component `"Assistant"` (`Resources/js/pages/Assistant.tsx`) with `appName`, `taskCount`, `agentName`, `realtimeHubPath`, `builtInTools`, and `tasks`. |
| `POST /api/assistant/runs` | Accepts `{ "prompt": string }` (1–500 chars), starts the assistant workflow, and returns `202` with `{ "runId": string, "created": boolean }` (or `400` `ValidationProblemDetails`). |
| `POST /api/assistant/approvals/{tokenId}` | Accepts `{ "decisions": [{ "requestId": string, "approved": boolean, "reason"?: string }] }` and resolves the waiting workflow token (`200` `{ "resolved": true, "runId": string }`, or `404`/`409` `{ "resolved": false, "runId"?: string, "reason"?: string }`). |
| `GET /api/workflows/{runId}` | Fallback polling endpoint returning run status (`Pending`, `Running`, `Waiting`, `Completed`, `Failed`, `Cancelled`), steps, and token metadata without raw payloads. |

The assistant subscribes to the `workflows:{runId}` SignalR channel for `"agent.delta"` text chunks and `"agent.approval_required"` batches, and polls `GET /api/workflows/{runId}` every 1500 ms while a run is active. The sidebar displays all 10 built-in descriptors returned by `KernFrameworkTools.DescribeBuiltInTools()` alongside the live playground `tasks` list, while the `playground.task-assistant` agent invokes `kern_list_routes`, `kern_queue_status`, `list_tasks`, and approval-gated `complete_task` (`ApprovalRequiredAIFunction`).

