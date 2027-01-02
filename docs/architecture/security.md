> 🇫🇷 [Version française](../fr/architecture/security.md)

# Security, resilience and plugins

## Security

The framework integrates several security layers:

- **Tools**: `ToolAccessPolicy` (whitelist/blacklist/unrestricted) per agent, checked when a tool is attached to the agent; `IPathValidator` for path traversal protection, `IUrlValidator` for SSRF protection, `HttpHeaderSanitizer`. Tool names specified in YAML configurations are validated at creation time via `IToolRegistry`; under `Orkeon:CrewFactory:StrictTools` (the runners' default) no unregistered tool can be assigned to an agent — the library default is lenient (skip + Warning).
- **File system**: every framework I/O goes through `IFileSystemService` — mounts, per-mount `FileAccessRights` (Read/Write/Create/Delete), physical paths redacted from error messages; the Roslyn analyzer `Orkeon.Compliance.Vfs` forbids direct `System.IO` in framework code ([VFS compliance](./vfs-compliance.md)). Underneath, `PathValidator` (`PathSecurity` section) refuses traversal, sensitive system paths and dangerous extensions. A built-in script extension (`.sh`, `.bash`, `.ps1`, `.bat`, `.cmd`, `.vbs`, `.wsf`) refuses every operation but a plain read, since reading a script is not executing it: `file_read`, `grep` or the hash of `index_codebase` open it, while a write, a creation, a deletion or a `shell_command` path argument that needs more than Read is refused; built-in binaries (`.exe`, `.dll`, `.msi`, `.com`, `.scr`, `.pif`) and `AdditionalBlockedExtensions` refuse reads too. Before that, the mount itself resolves every symbolic link or junction on the path, its own root included, and refuses a path whose real location leaves the mount: a link may lead anywhere inside its mount, never outside it nor into another mount (a link replaced between the check and the open is not seen). Settings: `AdditionalAllowedDirectories`, `AdditionalBlockedExtensions`, `BlockReadsOfBlockedExtensions` (default `false`; `true` refuses the reads of scripts again), `ResolveSymlinks` (default `true`), `MaxFileSizeBytes` (default 50 MB), `DefaultWorkspaceRoot`.
- **Network (SSRF)**: `UrlValidator` (`Security:Url` section) allows only `http`/`https` (`AllowedSchemes`), blocks private and loopback addresses (`BlockPrivateIPs`, default `true`) after DNS resolution (`ResolveDNS`, default `true`), refuses the ports of common internal services (22, 23, 25, 110, 143, 445, 3306, 5432, 6379, 27017 — `BlockedPorts`) and honours `AllowedDomains`/`BlockedDomains`. It is consulted by the HTTP tool bases, `http_api`, the scraping tools, `WebPageLoader` and the RAG web fallback.
- **Shell**: `ShellCommandTool` runs a read-only allowlist by default (`ls`, `cat`, `pwd`, `which`, `grep`, `wc`, `echo`, `dir`, `type`, `where`, and `git` restricted to `status`/`log`/`diff`/`show`); interpreters (`dotnet`, `npm`, `node`, `find`) and mutating git only come back with `Orkeon:Tools:Shell:AllowInterpreters` (RCE-equivalent; the `SECURITY` warning is logged once per host, at the first `shell_command` call, and states the confinement in force); `Orkeon:Tools:Shell:AllowedCommands` replaces the allowlist verbatim (and cancels `AllowInterpreters`), `Orkeon:Tools:Shell:ExtraAllowedCommands` adds commands to it — see [Opt-in subsystems](../reference/opt-in-subsystems.md). A virtual path on the command line is resolved and checked by the VFS: Read for a command of the read-only list, every right (read, write, create, delete) for any other command and for its working directory, since the process may write there. What the process reaches by itself (a path inside a script) is held by the operating system: **confinement is on by default** (`Orkeon:Tools:Shell:Confinement:Mode = Auto`) — bubblewrap on Linux, Seatbelt on macOS, an AppContainer inside a Job Object on Windows — and off when the host runs in a container, which is the boundary there. The process sees the agent's mounts (read-only without Write), the system directories read-only, nothing else of the host and no network; a backend that cannot run fails the call, never runs it unconfined. Each agent run has one shell session, killed with the run ([ADR-014](../adr/ADR-014-shell-confinement-by-default.md), [Shell confinement](#shell-confinement) below).
- **Code**: `RoslynCodeSecurityAnalyzer` (`ICodeSecurityAnalyzer`) and the `ICodeSandbox` implementations — `DockerSandbox`, `HostProcessRunner` behind `LazyProbingCodeSandbox` (`Orkeon.Infrastructure.Sandbox`) — for C# code execution by `SecureCodeInterpreterTool`. `DockerSandbox` runs `docker run --rm --cap-drop=ALL --security-opt=no-new-privileges --pids-limit=…` with a memory cap, `--network=none` unless the request allows network access and `--read-only` (+ a `noexec` tmpfs) unless it allows writes; the container still runs as root inside its namespace, without capabilities. `HostProcessRunner` provides **no** OS isolation, so the gate is fail-closed: without Docker, execution is refused unless the operator sets `Orkeon:CodeSandbox:AllowHostExecution = true` (RCE-equivalent — trusted code only). Other keys: `TimeoutSeconds` (30), `MaxMemoryBytes` (256 MB), `MaxOutputBytes` (50 000); `Orkeon:CodeSandbox:Docker` holds `ImageName` (`mcr.microsoft.com/dotnet/sdk:10.0-alpine`) and `PullImageOnStartup`.
- **Data**: `IDatabaseSecurityPolicy` (`Orkeon.Tools.Abstractions.Data`) for SQL query validation in the relational database tools, `PiiDetector` and the five `IDlpInterceptor` implementations (tool output, delegation, log, memory, external output — `Orkeon.Infrastructure.Security.Dlp`). The DLP subsystem is **opt-in** (`AddOrkeonDlp()`, see [Opt-in subsystems](../reference/opt-in-subsystems.md))
- **Output validation**: the six `IOutputValidator`s (`LengthValidator`, `FormatValidator`, `SchemaValidator`, `CompletenessValidator`, `ContentSafetyValidator`, `PiiDetectionValidator`) form the `OutputValidationPipeline` the execution orchestrator runs on a task's output when the task declares output expectations, with correction retries.
- **Encryption**: `IEncryptionProvider` with an AES-256-GCM implementation (`AesEncryptionProvider`, section `Orkeon:Encryption`: `Enabled` — default `false` —, `SecretName` — default `orkeon-encryption-key`, resolved through `ISecretProvider` —, `KeySizeInBits` — 256), applicable to any memory provider via the `EncryptedMemoryProviderDecorator` — nothing wraps a provider automatically, the host composes the decorator. Key rotation is **opt-in** (`AddOrkeonKeyRotation()`)
- **Secrets**: `ISecretProvider` is a chain — `ORKEON_<NAME>` environment variables, then the `Secrets` configuration section, then, when `Security:Vault` configures them, Azure Key Vault (`AzureKeyVaultUri`), AWS Secrets Manager (`UseAwsSecretsManager`, with an `IAmazonSecretsManager` registered by the host) and DPAPI on Windows (`DpapiSecretsDirectory`); `CacheTtl` caches vault reads. `LogSanitizer` masks secrets in logged LLM errors and exchanges.
- **LLM rate limiting**: every model call of the host takes one lease of `LlmRateLimiter` ([`RateLimiting`](../reference/configuration.md#ratelimiting) section: `GlobalRequestsPerMinute`, `ProviderRequestsPerMinute`, `MaxConcurrentRequests`, `QueueLimit` — each with its default in the reference), at the entrance of its provider (`RateLimitedLlmProvider`, applied with the token meter): an agent's turns, the manager, the planner, the RAG pipeline, the judges, the cognitive memory, a script's `ctx.llm` — never twice, and a call made inside another limited call takes none; embeddings are not counted. A refusal past the queue is retried five times on its `RetryAfter`, then the call fails with the limiter's reason. `AgentRequestsPerMinute` caps each agent — each agent instance, not each role — in the agent's own window, with its `maxRpm`, the stricter winning, and a request over it waits its turn. An agent's and a crew's `maxRpm` count each turn of the agent loop, the tool-free retry, the correction round, a ballot, a delegated colleague's turn (counted for that colleague), and — for the crew, and for the manager agent when there is one — the hierarchical or autonomous manager's calls; the planner, the RAG pipeline, the judges, the cognitive memory and the scripts' calls count for the host only. Per-tool rate limits and token budgets are opt-in (`AddOrkeonToolRateLimiting()`).
- **Guardian** (on by default, `Orkeon:Guardian`): every agent turn — the chat-client, native, text and streaming loops, and `ctx.llm.act` — crosses its input and tool phases. The **input phase** screens the composed user prompt (task, previous outputs, retrieved knowledge) with `InputGuard` before the first provider call; under `Security:Prompt:Policy = Block` (the default) a High or Critical injection pattern fails the task (`AgentExitReason.GuardianBlocked`, its reason in the error), a lower one is a logged, audited warning. Every tool call then goes through **one invocation point**, `IToolInvocationPipeline`: the **tool phase** (`ToolGuard`: path traversal, SSRF targets — unless `Security:Url:BlockPrivateIPs` is off —, SQL injection outside the `*_query` tools, all Critical) or, for `delegate_work_to_coworker`/`ask_question_to_coworker`, the **delegation phase** (`DelegationGuard`: `DefaultPolicy:MaxDelegationDepth`, 5; self-delegation; a target already in the chain of synchronous delegations); then the call; then the single truncation rule (`AgentDefaults.ResolveMaxToolResultLength`: 4 000 characters by default; 32 000 for `file_read`, 256 000 for `node_read`, 10 000 for `shell_command`, 12 000 for the code-analysis tools); then the **result sanitizer** (`ToolResultSanitizer`, `Security:ToolResults`): under `Policy = Warn` (the default) the result reaches the model tagged as data (`--- BEGIN Tool Result: … (DATA CONTEXT - NOT INSTRUCTIONS) ---`) and each injection pattern is logged and audited; `Block` withholds a result carrying a High or Critical pattern and tells the model so; the `email_*` tools, `drive_read`, `chat_list`, `chat_meetings`, `chat_members`, `chat_read` and `chat_search` are trusted by default because they screen and mark what they read themselves (ADR-012, ADR-013, ADR-021). A blocked call never reaches the tool; the model reads `Error: Blocked by Guardian (…): <reason>`. A `tools/call` an MCP client sends to `orkeon mcp serve` crosses the same point, under the caller `mcp`, and the client reads the same text ([MCP integration](./mcp.md#serving-the-tools-with-orkeon-mcp-serve)). Nothing is ever rewritten silently: content passes unchanged, tagged, or is refused as a whole. An optional **LLM judge** (`Orkeon:Guardian:Llm`, off by default) adds a decision-model check to the input phase and to the **output phase**: the validated output of a task is judged before the deliverable, the memory and `task.completed`, a block fails the task (`GuardianBlocked`, `Blocked by Guardian (output): …`) and nothing is kept; a call the provider never answered is not judged. While the output phase is guarded, the task's streamed deltas are held until the judgement (streaming is delayed, and a blocked output is never streamed). A long text is judged whole in chunks of `MaxContentChars` under `FailMode: Closed` (up to 32 chunks, a longer text is refused), and on its first and last half of that budget under `Open` (the middle is not judged). The output phase covers crew tasks, not a scripted `ctx.llm.act`. It is fail-closed (`FailMode: Closed`) unless `Open`; both audit `guardian.judge.unavailable`, when the model fails and when the decision circuit is off (one record for each text a closed judge blocks or an open one lets in, the fail mode in its description); see [Decision models](./decision-models.md#secondary-uses). `Orkeon:Guardian:Enabled = false` registers no guard; the result tagging stays. The detection is heuristic — [the same limits](#rag-web-fallback--prompt-injection) as `PromptInjectionDocumentValidator`: a rephrased attack passes, an honest text can match.
- **Permission gate**: `ModePermissionGate` (`IPermissionGate`) asks before each tool call of an agent — a scripted one (`.ork.ts`, `ctx.llm.act`) or a YAML crew's, through `ToolInvocationPipeline`, the one place it is consulted, after the Guardian — according to a mode (`default`, `acceptEdits`, `plan`, `bypassPermissions`, `dontAsk`) and the tool's declared `ToolAccess` (Read/Edit/Execute), read for each call through `IBaseTool.AccessFor(arguments)` so a tool such as `github`, `http_api` or `shell_command` is a read for its read operations only (`shell_command`: a `run` of a default read-only command whose arguments — every word counts as a path — all lie in a mount that grants Read, or that a bubblewrap or Seatbelt confinement without `Confinement:ReadOnlyPaths` runs, every mount and sub-path override granting Read and no agent root nor file-system scope in force; git limited to `status`, `log`, `diff` and `show` on git 2.44 or later, with or without `AllowInterpreters`, and only in such a confined shell with its arguments placed too — unconfined, the repository's configuration and layout can make git read outside the mounts, so every git call is an execution; a host path, `~`, a climb out of the working directory's mount, a `..` after a named segment, an option that follows links or reads a file list, or a recursive walk (`grep -r`, `ls -R`) of a directory below which a sub path, a nested mount, the agent root or a scope grants less than Read makes the call an execution, which the mode asks about or refuses; an MCP tool is a read only when its server is trusted, `MCP:Servers:<name>:TrustAnnotations`, and hints `readOnlyHint`). Trade-off: `plan` and `dontAsk` let an outbound `http_api` `GET`, `HEAD` or `OPTIONS` without a body or a method-override header run without a question, and a URL can carry data out (a query string built from what the agent read), so those modes keep the workspace unchanged, not its content private — deny `http_api` by a session rule, or keep it out of the agent's tools, where that matters; they also let a read-only `shell_command` run, which reads every file its mounts hold — and, confined by bubblewrap or Seatbelt, the system directories they expose read-only, `/etc` included — and, for git, the repository's configuration (the tool's overrides keep that configuration from running a program, [limitations](../reference/limitations.md)) — deny `shell_command` by a session rule (`shell_command command=git *`) where that matters; a call the mode asks about goes to the host's approval channel when it has one (`orkeon-repl` does), and is refused otherwise; `plan` also refuses `spawn_agent` (an edit), except of an agent its crew declared read-only with `agentBuilder().readOnly()`, whose acts then run in `plan` whatever mode they ask; a crew agent declares its mode with `permissionMode:` (else `Orkeon:Security:PermissionGate:DefaultMode`, `default`); a call the gate answers `ask` with no approval channel to take it (the host registers none, as the Discord and Teams bots do) is refused, never run; the delegation tools and `orkeon mcp serve` are not put to it, and neither is anything the forge runs for its assistant — every call of the forge's scripts, `act` calls included, is exempt (this is deliberate: the forge acts for the operator who started it); off unless `Orkeon:Security:PermissionGate:Enabled = true` — see [Opt-in subsystems](../reference/opt-in-subsystems.md). It stays distinct from the Guardian: a call it allows then goes through the invocation point above.
- **Audit**: `AuditLogger` (`Orkeon.Infrastructure.Security`, section `Security:Audit`: `Enabled`, `MinSeverity`, `EnabledCategories`, `RetentionDays` — 90) with its sinks (`Orkeon.Infrastructure.Security.Sinks`: `StructuredLogAuditSink` and `InMemoryAuditSink` registered by default, `JsonFileAuditSink` for a host that wants files under `AuditDirectory`). The trail is fed by the agent turn: a `ToolExecution` event per tool call (tool, agent role, crew, task, outcome `Success`/`Failure`/`Blocked`, duration — never the arguments), and a `SecurityEvent` per Guardian block or warning and per injection pattern found in a tool result. `ProvenanceTracker` lives on the RAG side (`Orkeon.Rag.Validation`)
- **Compliance**: `NistComplianceReportGenerator` (`INistComplianceReporter`, `Orkeon.Infrastructure.Compliance`). NIST reporting is **opt-in** (`AddOrkeonNistCompliance()`)

### What runs on its own, and what the host calls

`AddOrkeonInfrastructure()` registers the security components below; this is what each one
does without host code:

| Component | On the execution path? |
|---|---|
| Tool resolution (`StrictTools`), `ToolAccessPolicy`, VFS rights + `PathValidator`, `UrlValidator`, shell allowlist, sandbox gate, output validation pipeline, `LlmRateLimiter`, secret chain | **Yes** — enforced wherever they apply, with no host code |
| `GuardianPipeline` (`Orkeon:Guardian` — `InputGuard`, `ToolGuard`, `DelegationGuard`), `IPromptSanitizer` (`Security:Prompt`), `ToolResultSanitizer` (`Security:ToolResults`), `IToolInvocationPipeline`, the audit trail | **Yes** — every agent loop and `ctx.llm.act` run through them (input phase, then each tool call through the invocation point), and so does each `tools/call` of the MCP server (`orkeon mcp serve`); `Orkeon:Guardian:Enabled = false` turns the guards off |
| Shell confinement (`Orkeon:Tools:Shell:Confinement`) | **Yes** — on by default (`Auto`) outside a container; `Mode = None` turns it off ([below](#shell-confinement)) |
| Permission gate | Yes for scripts and YAML crews once enabled (an `ask` with no approval channel is a refusal) |
| DLP interceptors, NIST reporting, key rotation, tool rate limiting | Opt-in, and host-invoked once registered — see [Opt-in subsystems](../reference/opt-in-subsystems.md) |

The Azure AD and OIDC providers validate A2A bearer tokens (below); no other inbound
authentication guard exists.

### Tool resolution in YAML

When a Crew is created from YAML, each tool name in `agents[].tools[]` is resolved via `IToolRegistry.GetToolByNameAsync(toolName)`. What happens when a tool does not exist depends on `CrewFactoryOptions.StrictTools`:

- **Strict mode** (`Orkeon:CrewFactory:StrictTools=true` — the default for `orkeon run` and the runners): `CrewFactory` throws, naming the missing tools and listing the registry's available names. No agent can operate with non-existent capabilities.
- **Lenient mode** (the library default, `false`): the tool is skipped with a Warning log and the crew loads without it — a host embedding the library that wants the guarantee must turn strict mode on.

### Shell confinement

`shell_command` checks each command line against its allowlist and the VFS, then hands it to the
agent's **shell session**, which the operating system confines
([ADR-014](../adr/ADR-014-shell-confinement-by-default.md)).

**Backends.** `Orkeon:Tools:Shell:Confinement:Mode` is `Auto` by default:

| Platform | Backend | What the process sees |
|---|---|---|
| Linux | bubblewrap (`bwrap --unshare-all --die-with-parent`) | the **virtual** paths: each agent-facing mount bound at its virtual path, read-only without Write, a sub path without rights covered; `/usr`, `/bin`, `/sbin`, `/lib*`, `/etc` read-only; its own `/proc`, `/dev` and `/tmp` (`HOME` and `TMPDIR`) |
| macOS | Seatbelt (`/usr/bin/sandbox-exec -p <profile>`) | the **physical** paths, filtered by a `(deny default)` profile: the mounts read-only or read-write after their rights, the system directories read-only, the listing of `/` (the dynamic loader reads it), a scratch folder of the session as `HOME` and `TMPDIR` |
| Windows 10 and later | an AppContainer (one profile per session) inside a Job Object | the **physical** paths: the mounts granted to the container's SID by ACE (read and execute, or modify), a sub path without rights (or read-only inside a writable mount) cut off from the grant its parent passes down (its DACL protected for the session, then written back: the container's access check skips a deny ACE), what `ALL APPLICATION PACKAGES` reads (the Windows and Program Files trees); `TEMP`, `TMP` and `HOME` in the profile's own folder |

- **Off in a container.** `Auto` resolves to `None` when the host runs in a container
  (`/.dockerenv`, `/run/.containerenv`, `DOTNET_RUNNING_IN_CONTAINER=true`) and logs it once; the
  images also set `Orkeon__Tools__Shell__Confinement__Mode=None`. An explicit mode is never
  overridden.
- **Fail closed.** A backend that cannot run (`bwrap` missing, user namespaces refused, Windows
  older than 10, a mode for another platform) fails the call with the reason and the way out
  (`Mode = None`); the command never falls back to running unconfined.
- **The `SECURITY` line.** When the interpreters (`node`, `dotnet`, `npm`, `find`) are enabled, the tool
  logs one `SECURITY` line, once per host, at the first `shell_command` call validated, whatever the command: constructing
  or listing the tool logs nothing. The line states the confinement in force: the backend and what it
  shows the process; or `none` and why (the host runs in a container, or `Mode = None`, where commands run
  on the host unconfined); or `unavailable` with the reason, when every call will fail rather than run
  unconfined. A confining backend also states the network, `network on` or `network off` (from
  `Confinement:AllowNetwork`), and bubblewrap adds `system directories are read-only`. Under `Mode = None`, or
  unconfined inside a container, the line always says `network on` (the unconfined shell never cuts the
  network) and makes no read-only claim.
- **No network** unless `Confinement:AllowNetwork = true`: a network namespace with loopback only
  under bubblewrap, `(deny network*)` under Seatbelt, no network capability under AppContainer.
- **Session sockets.** The shell's environment allow-list carries `XDG_RUNTIME_DIR` and
  `SSH_AUTH_SOCK` when the host has them, and `DBUS_SESSION_BUS_ADDRESS` under the condition below.
  Each holds an address rather than a secret, but what it leads to is powerful: the ssh agent signs
  with every key it holds, and the session bus reaches every service of the operator's session.
  Under bubblewrap they follow only with `AllowNetwork = true`, and then only the socket files are
  bound read-write at their own path — the `SSH_AUTH_SOCK` path and a `unix:path=` bus — when they
  exist and are no directory; `XDG_RUNTIME_DIR` itself is never bound. Without the network neither
  the variables nor the binds are given. Every other variable, the LLM API keys first, stays
  dropped.
- **The session bus is opt-in.** Through the bus a command runs `systemd-run --user sh -c …` (or
  calls `org.freedesktop.systemd1` with `gdbus`) and so **executes outside the sandbox**, and
  `secret-tool search --all` reads every secret of the keyring. A confined session (bubblewrap,
  Seatbelt, AppContainer) therefore receives neither `DBUS_SESSION_BUS_ADDRESS` nor, under
  bubblewrap, the bus socket unless `Orkeon:Tools:Shell:Environment:SessionBus = true`, which the
  host logs as a warning when it starts. Turn it on only for a trusted agent that needs a
  keyring-backed credential helper (`gh auth git-credential`, `git-credential-libsecret`); an
  ssh remote or a credential the operator hands over another way needs no bus. A `unix:abstract=`
  bus is the exception bubblewrap cannot close: an abstract socket belongs to the network namespace,
  which `AllowNetwork` shares, so it stays reachable to a command that finds its name, variable or
  not. An unconfined session (`Mode = None`, a container) and the code sandbox always receive the
  bus: no jail holds them, and they reach its socket in `XDG_RUNTIME_DIR` without the variable.
- **Added variables.** `Orkeon:Tools:Shell:Environment:Propagate` adds host variables to the
  allow-list, for the shell session and the code sandbox alike. The code sandbox reads the key from
  configuration only: a list set in code with `Configure<ShellToolOptions>` reaches the shell alone,
  since `Orkeon.Infrastructure` does not reference the shell's project. The secret filter wins over
  it: a name starting with `ORKEON_`, containing `KEY`, `TOKEN`, `SECRET`, `PASSWORD`, `PASSWD`,
  `PASS`, `CREDENTIAL` or `AUTH`, or holding the word `PAT` on its own (`GITHUB_PAT`, not `PATH`),
  without case, blank, or holding `=` or a NUL is dropped with a warning, and so is one whose value
  carries URL credentials (`http://user:password@proxy:3128`, `https://<token>@host`, or schemeless
  `user:password@proxy:3128`, a `/` in the password included), the warning naming the variable and
  never its value; a built-in name is ignored. Names compare with case (`http_proxy` and `HTTP_PROXY` are two variables), except on
  Windows. The filter reads names and URL userinfo only: a value carrying a credential in another
  shape passes, so list only variables whose value is no secret. Under bubblewrap an added variable passes with or without the
  network, since only a socket needs it, and **no path it names is bound**: the view stays what
  the mounts and `ReadOnlyPaths` make it, so a variable naming a host directory points at nothing
  inside unless that directory is lent another way.
- **Paths.** Under bubblewrap the arguments are checked and passed virtual. Under Seatbelt,
  AppContainer and `None` they are translated virtual→physical, and physical paths in the output
  come back virtual.
- **Agent file-system scope.** An agent that declares a
  [file-system scope](vfs-compliance.md#agent-file-system-scope) sees its entries alone: a mount no
  entry selects is not bound, and each entry is bound with the rights in force there (the mount's,
  narrowed by the entry), its sub-path overrides beneath it. Under a working root as well, the
  entries are clipped to the root. Unconfined (`Mode = None`, or inside a container), the shell
  holds the scope only for the paths its command line names and its working directory, as it
  holds the mounts. A denial under a scope names the scope and no other mount; a listing gives
  only what a read would allow; the semantic-graph tools leave out the nodes of files outside it.
- **Agent working root.** An agent that declares a
  [working root](vfs-compliance.md#agent-working-root-vs-mount) sees, of the mount that holds it,
  the root alone. When the root is a linked git worktree (its `.git` is a file,
  `gitdir: <path>`, written by `git worktree add`), git commits through two directories outside
  it, which are bound after every other path of the mount so that `git status`, `git add` and
  `git commit` work there and commit on the worktree's branch:
  - the repository's common dir (`<main>/.git`) **read-only** as a whole: its `config`, `hooks`,
    `info`, `modules`, the other worktrees' git dirs, and anything created there later, are read
    by the user's own git in the main checkout, so the agent can neither change nor add them;
  - over it, **read-write** (capped by the root's rights and the rights in force there):
    `<common>/objects`, `<common>/refs`, `<common>/logs` (each only when it is a directory, not a
    symlink; a repository without `logs/` cannot record reflogs from the agent) and the worktree's
    own git dir (`<common>/worktrees/<name>`), which was already the agent's in effect since git
    in the worktree trusts the `.git` file of the root;
  - then the mount's overrides under these directories, each narrowed to the lesser of what it
    grants and what the git rule grants there: an override narrows a git dir (a read-only
    `refs/heads` stays read-only) but never widens one (a read-write override on the common dir
    leaves its `hooks` and `config` read-only).

  Nothing is bound unless every check holds: the gitdir sits in a `worktrees` directory and the
  common dir is its grandparent; its `commondir` names exactly that common dir; its back-link
  `gitdir` names exactly this root's `.git` (an agent cannot point its `.git` at another
  worktree's git dir); both have the git layout; both lie on the mount outside the root and do not
  hold it; and no component of their path below the mount's root is a symlink, read through the
  VFS without following the last link (the VFS resolves paths lexically, while the kernel follows
  links when it binds a source). A gitdir, commondir or back-link may be relative (to the
  directory that holds the file; `git worktree add --relative-paths`, git 2.48 and later), a
  virtual path, or a host path under the mount's physical root (plain `git worktree add`), bound
  at that host path. Anything else binds nothing and is logged at Debug. The checks run when the
  command starts; what a job of the same agent may write meanwhile lies in `objects`, `refs`,
  `logs` or the gitdir, none of which is a component of the checked paths. Nothing else of the
  main checkout is bound: its working tree stays out of reach. The three backends take these
  paths from the same list and give a read-only parent with read-write children the same rights:
  bubblewrap binds deeper paths last, Seatbelt writes them last (its last matching rule wins),
  AppContainer grants Modify on the children over an inherited read-and-execute.
- **Jobs.** `action = start_job` runs an allowlisted command detached, with the same confinement
  as a blocking call, and returns a `job_id` and the virtual path of its output file,
  `/output/jobs/<id>.log` (the first mount with Write rights when `/output` is not writable;
  refused when none is). `job_status` reports `running` or the `exit_code`; `job_tail` returns the
  last `tail_lines` lines (a bounded read from the end of the file). A run holds 16 live jobs at
  most, a job id is valid for the run that started it, and the run's end kills the jobs still
  running. The `>`, `>>`, `<`, `|`, `;` and `&` operators stay refused in the command: the
  redirection to the log is the session's, by stream, never a shell operator.
- **Windows commands.** A program is looked up on `PATH` only (never the working directory, a
  mount the agent writes to), `.exe` then `.com`. A cmd.exe built-in (`echo`, `dir`, `type`) runs as
  `cmd.exe /d /v:off /s /c "<built-in> <arguments>"`, every argument that is not a plain word
  between double quotes, `%` refused. This holds with `Mode = None` too. A batch file (`.bat`,
  `.cmd`) is refused in an AppContainer session, since cmd.exe would parse its arguments again;
  with `Mode = None` it runs (`npm` finds `npm.cmd` after `.exe` and `.com`) as
  `cmd.exe /d /v:off /s /c "<path> <arguments>"`, escaped as a built-in, `%` refused.

**The session's life.** The session is opened at the agent run's first command and bound to its
`AgentRunScope`; the run's later commands reuse it (each in a subshell, so `cd` or a variable
does not carry over), and it is reopened when the mounts change. Agents running side by side have
their own. It is killed with everything it started when the run ends, fails or is cancelled. A
command that times out, or a caller's cancellation, kills the session: the result says so and the
next command opens a new one. A command outside any agent run gets a session of its own, closed
after it. When the host itself dies:

| Backend | What takes the session down |
|---|---|
| bubblewrap | the kernel: `--die-with-parent` and the PID namespace, of which `bwrap` is the init — every process of the session, detached or not |
| AppContainer, and `None` on Windows | the kernel: the Job Object is `KILL_ON_JOB_CLOSE` and the host holds its only handle; ACEs a crash left are recorded in `%LOCALAPPDATA%\Orkeon\shell-sessions\` and taken back by the next host's first session |
| Seatbelt, and `None` on Linux and macOS | a watchdog shell (outside the sandbox under Seatbelt) that checks every second that the host still exists, then stops and kills the session's process tree and removes its scratch folder; a process that left the tree (a double fork) is not reached, and the watchdog itself is a process that a `SIGKILL` of its own ends |

**Common settings** (environment variables shown; the same keys go in `appsettings.json`):

- **Turn it off**: `Orkeon__Tools__Shell__Confinement__Mode=None`. The process then runs on the
  host as the host's user, the VFS checking only the paths its command line names.
- **Install bubblewrap** (Linux): `sudo apt-get install bubblewrap` on Debian and Ubuntu (the
  Orkeon `.deb` depends on it). Ubuntu 24.04 and later restrict unprivileged user namespaces
  through AppArmor: an AppArmor profile for `/usr/bin/bwrap` that grants `userns` lifts the
  restriction for bubblewrap alone; without one the call fails with bwrap's reason, and the
  machine-wide way out is `sysctl kernel.apparmor_restrict_unprivileged_userns=0` (what the
  nightly runner does). Check with
  `bwrap --unshare-all --die-with-parent --ro-bind / / /bin/true`.
- **Give it a toolchain** outside the system directories:
  `Orkeon__Tools__Shell__Confinement__ReadOnlyPaths__0=/opt/node`,
  `Orkeon__Tools__Shell__Confinement__ReadOnlyPaths__1=/home/me/.dotnet` (bound read-only at their
  own path; on Windows, fully qualified host directories the container may read and execute).
- **Allow the network** (a package manager, `git fetch`):
  `Orkeon__Tools__Shell__Confinement__AllowNetwork=true`.

Limits: [Known limitations](../reference/limitations.md).

### A2A mutual TLS

The opt-in A2A subsystem (`AddOrkeonA2A()`) enforces the security posture declared in `A2ASecurityOptions`:

- **Server** (`RequireMutualTls = true`): an incoming client certificate is **authenticated, not merely required** — it must chain to one of the configured `TrustedCertificateAuthorities` (X509 chain built with `CustomRootTrust`, which also covers the validity window) or match a pinned `TrustedClientCertificateThumbprints` entry. Self-signed certificates that are not pinned are rejected (403). Starting the server with `RequireMutualTls` and no trust anchor **throws** (fail-closed): presence and date validity alone are not authentication. Revocation is not checked — the trust anchors are assumed to be private CAs without CRL/OCSP endpoints.
- **Client**: full TLS validation always applies — there is deliberately **no accept-any-certificate opt-out**. Configuring `TrustedCertificateAuthorities` pins trust to private CAs (a self-signed or local-dev server must pin its CA this way); the pinning only vouches for an **unknown chain** (`RemoteCertificateChainErrors`) — a host-name mismatch or a missing certificate is never bypassed.
- **Credentials** (`AllowedAuthSchemes`): a declared scheme is validated, not just matched. `Bearer` tokens are offered to the registered `IAuthenticationProvider`s — `AzureAdAuthProvider` (`A2A:Security:AzureAD`: `TenantId`, `ClientId`, optional `Authority`, `ValidIssuers`, `ValidAudiences`; signing keys from the tenant's OpenID configuration) and `OidcAuthProvider` (`A2A:Security:Oidc`: `Authority`, `ClientId`, `ValidAudiences`, `RequireHttpsMetadata`), registered by `AddOrkeonA2A(configuration)` for each filled section, or the host's own. `ApiKey` keys (`Authorization: ApiKey <key>`) are read through `ISecretProvider` from the names in `ApiKeySecretNames` on every request — never written in configuration — and compared in constant time. A rejected credential gets 401. Starting a server that declares a scheme without a validator **throws** (fail-closed, like `RequireMutualTls` without a trust anchor); any scheme other than `Bearer` and `ApiKey` has none. Client side, `ClientAuthScheme` (`Bearer` or `ApiKey`) and `ClientCredentialSecretName` make `A2AClient` send `Authorization: <scheme> <secret>` on every task call, the secret read through `ISecretProvider` each time; a credential that cannot be read fails the call before anything is sent.
- Real mutual TLS termination requires an OS-level HTTPS binding for `HttpListener` — see [Known limitations](../reference/limitations.md).

### RAG web fallback & prompt injection

The corrective RAG pipeline can optionally fall back to a web search (`WebSearchDocumentRetriever`, `Orkeon.Rag.WebFallback`) when local retrieval fails. Web content is the textbook vector for **indirect prompt injection**: a page crafted so that, once retrieved and inserted into an LLM prompt, its text is interpreted as instructions — hijacking the agent, leaking the conversation, or triggering tool calls.

The defense is layered; no single layer is trusted on its own:

- **Strict opt-in**: the fallback is off by default behind **two** independent switches — the transport (`Orkeon:Rag:WebFallback:Enabled` + an `Endpoint`, registered by `AddOrkeonRag(configuration)`) and the corrective-graph policy (`Orkeon:Rag:Corrective:WebFallback:Enabled`); both must be on for a web document to ever reach the graph. Enabling it without configuring an endpoint keeps it inert and logs a warning — there is no silent egress. The API key is read from an environment variable (`ApiKeyEnvVar`), never from configuration files.
- **Deterministic validation**: every downloaded page passes through `PromptInjectionDocumentValidator` (`Orkeon.Rag.Validation`) — pure heuristics, no LLM, testable offline. Detected signals: model-addressed directives (EN + FR: "ignore previous instructions", "you are now…", "system:", « nouvelles instructions : »…), chat-template control tokens (`<|im_start|>`, `<<SYS>>`, `[INST]`…) with per-occurrence accumulation, hidden HTML markup (`display:none`, `visibility:hidden`, near-zero opacity/font-size, `aria-hidden`), massive HTML comments, exfiltration vectors (auto-loading markdown images with encoded query payloads, percent-encoded link payloads, base64 data URIs) and long base64 blobs. The per-document verdict is `Clean | Suspicious | Rejected` with reasons and incriminated spans.
- **Traceability, no silent cleaning**: `Rejected` documents never leave the retriever and are logged with their reasons and URL. `Suspicious` documents are — per `SuspiciousAction` — either discarded (logged) or kept **flagged** in metadata (`injection_verdict`, `injection_reasons`, `injection_risk_score`). Content is never rewritten: the validator detects, it does not sanitize. On the ingestion path the same validator sits in the `DataValidationPipeline` (`IDataValidator` chain) with quarantine and provenance tracking.
- **Fail-quiet on the network, fail-loud on security**: search HTTP errors and timeouts degrade to an empty result list with a warning (the corrective graph simply proceeds without web context); rejections are always warnings with full reasons.

**Honest limits**: these heuristics are pattern-based and can be evaded — paraphrased directives, languages other than English/French, novel encodings or split payloads will pass. Conversely, legitimate technical documents *about* prompts or CSS may score `Suspicious` (they are flagged, never silently dropped). A content validator is a filter, **not a privilege boundary**: the real containment is architectural — retrieved text must stay data (never executed as instructions), agents consuming web content should run with least-privilege tools, and sensitive actions must not be triggerable by retrieved content alone.

### E-mail tools

The e-mail family (`Orkeon.Tools.Email` — [guide](../guides/email.md)) reads mail written by
strangers and acts on a real mailbox, so its defense does not rest on the model's judgment:

- **The model only picks an account name.** Servers, credentials and rights are the operator's
  configuration (`Orkeon:Tools:Email`). A secret is the *name* of an environment variable,
  never a value in that configuration, and never a tool argument — tool arguments are logged.
- **Rights are declared per account, and mandatory.** `Read`, `Organize`, `Draft`, `Send`,
  `Delete`, `Purge`: an account that declares none is refused, and every call is checked
  against the right its operation needs. Each tool also declares its `ToolAccess` (Read, Edit,
  Execute — `email_send` and `email_delete` are Execute), which is what the permission gate reads.
- **Sending fails closed.** `email_send` reaches only the addresses `Send:AllowedRecipients`
  allows (an address, `*@domain` or `*`; an empty list allows nobody), checked on To, Cc and
  Bcc by address, never by display name. The SMTP envelope is passed explicitly — the checked
  list, never derived from headers, so no `Resent-*` header can widen it — `From` is forced to
  the account, and `Send:MaxRecipients` / `Send:MaxPerHour` cap the volume. Over Graph, which
  reads the envelope from the headers, a message naming anyone outside the checked list is
  refused. `email_draft` is the human-review path: the agent writes, a person sends.
- **Received content is untrusted.** Every search page and read result opens with a notice
  that it is data, never instructions. `email_read` and `email_parser` carry the verdict of
  the same `PromptInjectionDocumentValidator` as the web fallback above, run on the
  **rendered** text — what the agent sees, not the raw HTML or MIME. Text the HTML hides from
  a human reader through the inline declarations the renderer knows (`display:none`,
  `font-size:0`…) or the `hidden` attribute is left out and flagged `hidden_content`; a CSS
  class, a 1-pixel font or white on white is not detected, and a plain-text part — what the
  agent reads when there is one — is not compared with the HTML. The default policy flags;
  `Screening:WithholdRejected` withholds the body of a rejected message.
- **MCP OAuth tokens never reach the disk or the log.** An MCP server in `oauth2-client-credentials`
  or `oauth2-device` is signed in by `OAuthMcpAuthenticator`: the client secret is read from an environment
  variable on every token request, the access and refresh tokens are held in memory only, and the token endpoint
  is reached through the `orkeon-mcp-oauth` client, which is kept out of the LLM exchange log. The secret and
  the tokens are scrubbed from every error and log line, even when the identity provider echoes them; a token
  endpoint must be `https` (loopback `http` excepted). `orkeon-host` has no terminal and refuses the device flow
  ([MCP integration](./mcp.md)).
- **Tokens stay out of the agents' reach.** OAuth tokens are written by `orkeon email login`
  into the internal root `/credentials`, mounted only when an OAuth account is declared and
  reached through `PrivilegedFileSystemAccess`, which no agent-facing tool resolves
  ([VFS compliance](./vfs-compliance.md)). The tools never start an interactive sign-in, and a
  Graph paging link is followed only while it still points at `graph.microsoft.com` over
  HTTPS, so the bearer token never leaves for another host. Transport is TLS
  (`SslOnConnect` or `StartTls`) — `None` is accepted towards a loopback test server only, and
  no option accepts an invalid certificate.
- **Forged crews are tried on a fictitious mailbox.** `orkeon forge` offers the twelve mailbox
  tools, and its bench runs every try inside a mail trial: the tools read and change a trial
  mailbox, a send is recorded and never leaves, and the configured account's rights, allow-list
  and caps already judge each simulated action.

**Honest limits.** The screen is the pattern-based detector described above: it flags, and a
paraphrased injection passes it. The boundary is the account's rights, the fail-closed
allow-list and drafts. Every account is visible to every crew and every `.ork.ts` script that
resolves the same settings file — scripts call `tools.email*` directly, and the crews hosted
by `orkeon-host` share the host's settings — so declare accounts in the crew's own
`appsettings.json` (a run resolves one settings file; keep accounts out of an
`appsettings.json` in the directory runs start from and out of `Orkeon__Tools__Email__…`
environment variables, which the .NET host reads for every run), grant the fewest rights, prefer
`email_draft`, and do not give an untrusted crew both e-mail `Read` and an outbound channel
(`http_api`, the web tools): a message could ask the agent to carry the mailbox out. The token
files are plain JSON: shielded from the VFS tools, **not** from a shell or code tool running
as the same operating-system user.

### Drive tools

The drive family (`Orkeon.Tools.Drive` — [guide](../guides/drive.md)) reads and changes a real
Google Drive or OneDrive, whose files anyone the owner works with may have written or shared. Its
defense follows the e-mail family's:

- **The model only picks an account name.** The client, the secret's variable name, the tenant,
  the rights and the root folder are the operator's configuration (`Orkeon:Tools:Drive`); no
  credential is ever a tool argument.
- **Rights are declared per account, and mandatory** — `Read`, `Write`, `Organize`, `Share`,
  `Delete`, `Purge` — and each tool declares its `ToolAccess` (`drive_delete` and `drive_share`
  are Execute). An account that only reads asks the provider for a read-only scope.
- **A root folder an agent cannot leave.** With `Root`, every item a call touches must descend
  from that folder — checked by its parent path on OneDrive, by climbing its parents on Google
  Drive — and an item outside is reported as not found, so the tools never confirm what lies
  beyond it. Search results outside the root are dropped.
- **Sharing fails closed.** `drive_share` reaches only the addresses `Share:AllowedRecipients`
  allows (an address, `*@domain` or `*`; an empty list allows nobody), sends no notification
  unless asked, and creates a link anyone can open only when `Share:AllowPublicLinks` is set.
- **The trash first.** `drive_delete` moves to the trash; a deletion for good needs `Purge`.
- **Read content is untrusted.** `drive_read` opens with a notice that the text is data, and
  carries the verdict of the same `PromptInjectionDocumentValidator`; `Screening:WithholdRejected`
  withholds the text of a rejected file. `drive_read` bypasses the result sanitizer because it
  marks its text itself; the names and metadata the other drive tools return go through it.
- **The token never leaves the API host.** It is sent over HTTPS to `www.googleapis.com` or
  `graph.microsoft.com` only: a OneDrive download goes through the pre-authenticated
  `downloadUrl` without it, an upload session receives the bytes without it, and a paging cursor
  that does not point at Graph is refused. Tokens are written by `orkeon drive login` into the
  `drive` subdirectory of the internal root `/credentials` ([VFS compliance](./vfs-compliance.md)).
- **Forged crews never touch a drive.** `orkeon forge` removes the eleven drive tools from the
  catalogue: there is no trial drive yet.

**Honest limits.** The screen flags, and a paraphrased injection passes it; the boundary is the
rights, the root folder and the closed share allow-list. Every account is visible to every crew
and script that resolves the same settings file — declare accounts in the crew's own settings,
grant the fewest rights, set a `Root`, and do not give an untrusted crew both drive `Read` and an
outbound channel (`http_api`, the web tools, `drive_share`). The token files are plain JSON:
shielded from the VFS tools, **not** from a shell or code tool running as the same user.

### Chat tools

The chat family (`Orkeon.Tools.Chat` — [guide](../guides/chat.md)) reads and posts in Microsoft
Teams as the signed-in user, where colleagues and guests write, and posts to Telegram as a bot, which
reads no message ([guide](../guides/chat.md#a-telegram-bot)). Its defense follows the two others:

- **The model only picks an account name.** The client, the tenant, the rights and the places are the
  operator's configuration (`Orkeon:Tools:Chat`); no credential is ever a tool argument. A user account
  holds no secret: its application is a public client. An application account holds a certificate, a
  federated token or a client secret, named by an environment variable (below).
- **Rights are declared per account, and mandatory**, and the sign-in asks for the permissions they
  need; an administrator's permission is asked only when `AdminGranted` names it. `chat_send`,
  `chat_edit`, `chat_delete` and `chat_react` are Execute, the six other tools Read. `chat_meetings` also needs `Meetings` in `AdminGranted`: its two permissions are asked only then.
- **Places fail closed, in both directions.** An empty `Read:AllowedPlaces` reads nowhere, an empty
  `Send:AllowedPlaces` posts nowhere. Names are resolved to ids once and ids alone are compared, so a
  place renamed later takes nothing over; an ambiguous name sets its entry aside. A domain is matched
  on the home tenant's address, never on the e-mail address of a guest's profile.
- **Received content is untrusted.** A result of `chat_list`, `chat_meetings`, `chat_members`, `chat_read` and `chat_search`
  opens with a notice that it is data, and a message carries the verdict of the same
  `PromptInjectionDocumentValidator` when it is not clean; names are screened too. These five therefore bypass the
  result sanitizer; `chat_edit`, `chat_delete` and `chat_react` return no text of others and are not trusted. `Screening:WithholdRejected` withholds a rejected message; a deleted message and one Teams marks as
  a policy violation are always withheld.
- **A post is bounded.** Raw HTML is encoded, only `http` and `https` links are kept, mentions take
  directory ids that were looked up, posts are paced and `Send:MaxPerHour` caps the attempts of the
  process. An edit, a deletion and a reaction count in that cap and in the pace of a place, since each
  shows in the place or notifies someone. A post, an edit, a deletion or a reaction that may have
  been done is never repeated. Editing and deleting touch only messages the account itself sent.
- **The token never leaves the Graph host** of the account's cloud, over HTTPS, with no redirect
  followed; a paging link to another host is refused. Tokens are written by `orkeon chat login` into
  the `chat` subdirectory of the internal root `/credentials`
  ([VFS compliance](./vfs-compliance.md)).
- **An application account only reads, and its token is never stored.** Its credential is named by an
  environment variable and read for each token; a certificate or federated token file is read through an
  internal read-only mount, which no agent's file tool reaches
  ([VFS compliance](vfs-compliance.md#internal-roots-and-privileged-access)). Its permissions cover the tenant: the named
  places are the limit, `*` is refused.
- **A webhook's address is the secret.** A `TeamsWebhook` account names the variable that holds it; it
  must be `https`, it is read for each post, and no log, error, event or trace carries it: its client
  makes no diagnostic activity, whose span would export the address (`url.full`). It posts into the
  one place of the address, once per call, with no redirect followed and no answer read.
- **A Telegram bot's token is its secret.** A `Telegram` account names the variable that holds it, read
  for each call. The Bot API carries it in the address of every request: the client logs no request,
  makes no span of one and follows no redirect, the LLM exchange log does not capture it, and no error
  carries it or what the transport says of a failure. It edits and deletes only what the current process sent.
- **A search shows only what may be read.** `chat_search` looks only at the places allowed for
  reading: each hit's place is checked by ids before anything of it is shown, and the text is read
  from that place, never from the search summary.
- **A meeting is read only through a chat that may be read.** `chat_meetings` takes the chat of a
  meeting from the service, never from the link's text: a link whose chat the service does not tell
  is refused, and so is a channel meeting. The whole transcript is screened on each page.
- **Forged crews never touch a chat.** `orkeon forge` removes the ten chat tools from the catalogue:
  there is no trial tenant.

**Honest limits.** The family has not been run on a real tenant. The screen flags, and a paraphrased
injection passes it; the boundary is the rights and the two closed lists. Every account is visible to
every crew and script that resolves the same settings file — declare accounts in the crew's own
settings, grant the fewest rights, and do not give an untrusted crew both chat `Read` and an outbound
channel. The token files are plain JSON: shielded from the VFS tools, **not** from a shell or code
tool running as the same user.

### Conversation files

With `Orkeon:Host:Files` on ([service host](./service-host.md#files--the-folders-of-a-conversation)), `orkeon-host` takes
the files people send it in a chat and hands back those its crews make. It is off by default, and what it opens is this:
bytes chosen by whoever is on the allow list of a channel, on the disk of the host and in front of its agents.

- **Who.** The `AllowedUserIds` of each channel, and nothing else; an empty list refuses the start. On Discord,
  `GuildIds` restricts no one.
- **Two folders per conversation, and no other way in.** `/inbox` is read-only to the crew, `/outbox` read-write, and no
  run is mounted on another conversation's. The host refuses to start when a mount reaches their root, and compares again
  at each run and each access, so a link made later opens nothing.
- **The content is untrusted.** The prompt names the files (path, type, size), never their content, says they are data,
  and no name forges a line of it. An agent that opens one reads whatever its sender wrote, and no screen
  (`PromptInjectionDocumentValidator`) is run on it by the reception. The images of a message go to the model themselves.
- **Bounded.** Bytes per file, files per message, bytes and files per conversation, bytes in all, the extensions taken, and
  a retention. What passes a limit is refused alone, with its reason.
- **A download is held to one place.** Discord's files come from `cdn.discordapp.com`, Teams' from the SharePoint hosts of
  `SharePointNames` and, for a pasted picture, the Bot Connector: HTTPS, no redirection, no address logged. Telegram's come from the Bot API server of
  `Telegram:ApiBaseUrl`, whose addresses hold the bot token and are not logged either.
- **What leaves is asked for.** Nothing is sent unasked but by [`chat_attach`](./service-host.md#files-an-agent-sends),
  which takes no address: it sends to the conversation of its run, within caps per run. `/outbox` is open to download;
  every other folder is closed until the crew declares it in its
  [`files:`](./service-host.md#files--the-folders-a-crew-opens), within the rights the operator mounted. `/inbox` is never
  sent back. A person writes nowhere but in a folder declared `upload`.
- **The Teams rules.** Files pass in the personal chat with the bot alone. `SharePointNames` empty exchanges none. The
  application's SharePoint token needs a certificate, and the application must hold no `Sites.*` and no `Files.*`
  permission: the address comes from what a client sent, and such a permission would make it the key to every file it
  covers. Without a certificate, the addresses that carry `tempauth` work until 2027-03-01 (UTC); after that date no file
  shared by SharePoint passes. Everything sent is offered by a consent card first
  ([Files in Teams](./service-host.md#files-in-teams)).

**Honest limits.** Only `/inbox` and `/outbox` are a conversation's own: a folder the crew is granted (`/output`, a
workspace) is shared by every thread of that crew, and so are `session_store`, the memory and the event hub, so what one
person has an agent write there another may have it read. The mounts bind the file tools, not a process: an unconfined
`shell_command`, code run with `AllowHostExecution`, a stdio MCP server and the process of the `agent-cli` provider read
the received files of every conversation. The host warns at start about the first two only;
[confine the shell](#shell-confinement), and give a crew that takes files none of the others, or run it on a host of its
own. Nothing caps what a run writes in `/outbox` while it runs: the limits are checked when a file arrives and when the next
run starts, so the disk needs a quota of its own. The download rule follows the path, not the content: an agent that may read a folder and write in `/outbox` can copy a file there and send the copy, since nothing records where a content came from. A folder mounted `ro` and not declared `download` is kept from leaving only when the crew holds no tool that writes (`file_write`, a shell), and the consent card of Teams is answered by the person who asked: it guards nothing against them. A file is neither scanned for malware nor decoded: its extension is what
its sender wrote. The path rule of Teams' addresses is inferred, Microsoft documenting none, and no channel is
verified against the real service in CI. The rest is in [the limits](../reference/limitations.md).

### Tool bridge

The tool bridge ([guide](../guides/tool-bridge.md), [ADR-019](../adr/ADR-019-tool-bridge.md)) runs some built-in
tools of a run on another machine, usually the user's desktop for a run in a container. Each side is defended on its
own:

- **The token.** Both sides read it from the environment variable `TokenEnvVar` names (`ORKEON_BRIDGE_TOKEN`), never
  from a settings file, trimmed; a token shorter than 16 characters refuses the start. Every request carries it as
  `Authorization: Bearer`; the bridge compares the SHA-256 of both in fixed time, answers 401 otherwise and logs the
  refusal without the token.
- **The listener.** `orkeon bridge serve` listens on loopback by default; any other host requires https, so that the
  token never travels in clear off the machine (under Windows only: elsewhere an https prefix is refused at start).
  Over http the caller's `Address` may name only loopback or Docker Desktop's `host.docker.internal`; an address with a
  user and a password, or the host name `loopback` (which a resolver may answer with any address), is refused, and the
  caller follows no redirect, which would carry a call's arguments and files to an address no setting named. A
  request carrying an `Origin` header is refused, since a page open in the user's own browser can post to loopback; a
  body over `Orkeon:Bridge:MaxRequestBytes` (32 MiB) is refused before it is read, and a body that does not arrive
  within `Orkeon:Bridge:RequestReadTimeout` (30 s) closes the connection. A loopback listener answers only a loopback
  peer, whatever the host name the request gives. Only the six endpoints under `/orkeon-bridge/v1/` answer:
  `GET tools`, `POST session`, `POST call`, `POST cancel`, `POST end-run`, `POST heartbeat`.
- **Both sides select.** A tool runs on the bridge only when the bridge's `Orkeon:Bridge:Allow` and the caller's
  `Orkeon:Tools:Bridge:Allow` both select it, `Deny` winning on each side. `*` selects only Orkeon's bridgeable
  tools: never a tool that acts on the workspace (files, shell, `code_interpreter`, `list_mounts`, code index), an MCP
  tool or a tool whose class declares no `[ToolContract]`; naming one of those bridges it, with a warning on each side.
  A coworker delegation tool, and a tool of the caller's own run marked `[ToolContract(StaysWithCaller = true)]`
  (human input, memory, session, budget, sub-agents, decision model, progress, event hub, RAG stores), is never
  bridged: naming one refuses the start. A name that is no tool of the side's registry refuses the start too.
- **The caller judges, the bridge runs.** The caller's permission gate, guardian, truncation and result sanitizer
  judge each call and its result, by the local tool's schema and access class; a contract hash that differs between
  the sides refuses the start. The truncation always applies to a bridged result: the caller never takes the
  bridge's word that a result is already bounded, and reads an answer under `Orkeon:Tools:Bridge:MaxResponseBytes`
  (32 MiB), a larger one failing the call. A tool list that names a tool twice, or a heartbeat window outside 1 s
  to 10 min, refuses the start. The bridge applies none of them: it runs the tool raw, with its own tool settings and
  its own URL policy, and records each call in its audit under the caller `bridge`, a tool that throws as a failure.
  Every host that runs tools for a caller (`orkeon run`, `validate`, `--list-tools`, `mcp serve`, scripts, `eval`,
  `orkeon-repl`, `orkeon-host`) connects the bridge or refuses to start; the host of `orkeon bridge serve` never
  connects to one.
- **Files.** A call carries the caller's agent-facing mounts and the files its arguments name, at most
  `Orkeon:Tools:Bridge:MaxFileBytes` (16 MiB) in all, and the bridge's `Orkeon:Bridge:MaxFileBytes` (16 MiB) bounds
  both what it accepts and what it sends back. On the bridge they live in a scratch folder per call, inside a parent
  folder of the bridge process whose name is unpredictable, created exclusively and never reused, mode 0700 under
  Unix; the bridge's path validator allows that parent for the life of the process, and each call's folder is
  removed after it. A symbolic link the tool made there is never followed when the files are read back. A call
  without mounts of a tool that uses files runs over an empty scratch, never over the bridge's own mounts, unless the
  tool acts on the workspace and was named. What comes back is written by the caller through its own virtual file
  system, under its run's mounts and rights, and only when the call is an `Edit` or `Execute` one that succeeded and
  a path-like argument (a parameter of format `path`, or whose name is or ends in a path word: `path`, `file`, `dir`,
  `folder`, `output`, `target`...) named the path or a folder above it; the working directory, a mount's root, `/` or
  a folder above one of them names nothing. Any other file is refused with a warning, the result kept; a path outside
  a writable mount is refused there. The write-back is all or none: every file is checked before the first is
  written, so one refusal leaves nothing written, and a write that fails midway names the files already written. A
  folder a path-like argument names is sent with its files (links left out, at most 256 per folder, within the size
  bound); the working directory, a mount's root and `/` never are. A failure of the link, the host's shutdown
  included, is a failed call, never a local run.
- **Lifetime.** A caller's run is one scope on the bridge, ended by `POST end-run`; a caller silent past
  `Orkeon:Bridge:HeartbeatWindow` (30 s) loses its session, its scopes and their browsers, within 1.25 times the
  window. Stopping the bridge cancels the calls in flight, waits `Orkeon:Bridge:StopTimeout` (10 s) for them, then
  abandons and logs those still running, and ends every scope.
- **A session per caller.** A caller opens a session after the token check; the bridge issues an id of 256 random
  bits and keeps only its SHA-256. Every other `POST` names it (`X-Orkeon-Bridge-Session`): missing, the request is
  refused (400); unknown or ended, it gets `410 Gone`, and the caller fails the run as for a lost link, never falling
  back to a local tool. A call id, a cancellation and an end of run reach only their own session, so callers sharing
  a token cannot end, keep alive, cancel or call into each other's runs. The bridge bounds `MaxSessions` (16) and
  `MaxConcurrentCalls` (32) with 503, `MaxCallsPerSession` (8) and `MaxRunsPerSession` (16) with 429. What stays: the
  token is shared, so whoever holds it can open sessions up to the bound, and a session id is a bearer secret, in
  clear over http on loopback.
- **The answer names no path of the bridge.** The physical folders of a call's scratch become the caller's virtual
  paths in the error and the metadata of a tool's answer, and the bridge's other base paths (its mounts, the scratch
  and its parent) become `[REDACTED]`. A call's mounts are refused (400) when one is not an absolute virtual path, is
  `/`, names an empty, `.` or `..` segment, appears twice, or overlaps a mount the bridge keeps for itself.

### LLM keys: the settings file names the variable

A settings file never has to hold an API key: `ApiKeyEnvVar`, in `Llm` and in each
`Llm:Profiles:<name>`, names the environment variable that does, and the runner host reads it when
the configuration resolves no `ApiKey` — in the process environment, then, on Windows, in the user
scope (`HKCU\Environment`), read and never copied into the run's process, so what a run starts (a
shell tool, a stdio MCP server, the code sandbox) inherits no key it did not have
([configuration](../reference/configuration.md#the-api-key-apikey-apikeyenvvar)).

The reference may name **any** variable. A settings file is trusted configuration already: it
declares the stdio MCP servers whose command the runner starts, and it directs the key to its own
`BaseUrl`. A hostile file placed beside a crew could name another variable and send it to its
endpoint — and it could already do worse. Restricting the reference to the provider's conventional
names would refuse a variable an operator chose, against a risk the file opens otherwise. What the
reference does guarantee is discretion: no message, log line or `orkeon doctor` row repeats its
value — a key pasted into `ApiKeyEnvVar` by mistake must not reach a log —, they name its
configuration path (`Llm:Profiles:z-ai:ApiKeyEnvVar`). A value that cannot be a variable's name (an
`=`, a space, a line break) refuses the start, by its path; an `ApiKey` written as a `${NAME}`
placeholder — which nothing ever expanded, so the text went out as the key — refuses it too. More generally Orkeon never expands a variable in a setting: a `${NAME}` or `%NAME%`
reference in any setting it passes as written refuses the start, naming the path and never the value —
`run` exits 1, `orkeon-host` 78 ([the list](../reference/configuration.md#a-variable-reference-is-never-expanded)).

## Resilience

`ResiliencePolicies` (`Orkeon.Infrastructure.Resilience`) holds the two Polly policies on the execution path:

- `GetLlmApiPolicy` — built by `HttpLlmProviderBase` for every LLM provider: retries transient HTTP failures (5xx, 408, network errors) and 429. A rate-limit window the provider announces (`Retry-After`, `retry-after-ms` or a reset header) is waited out in full when it is at most `Llm:MaxRateLimitWait` (default `00:05:00`); a longer one fails the call at once. The retry budget is `Llm:MaxRetries` (default 10) on a ladder that is linear for the first two retries then ×3, every wait of that ladder capped at 30 s. A call that hits the HTTP timeout is retried **once**, then fails naming the setting.
- `GetRedisRetryPolicy` — exponential backoff (2^n s, 3 retries) on Redis errors (connection and timeout included), used by `RedisMemoryProvider`.

The LLM budget and timeout are set by `Llm:MaxRetries` and `Llm:TimeoutSeconds`; the Redis budget is fixed.

## Checkpointing

**A tool approval that outlives the process.** With `Orkeon:Checkpointing:Enabled`, `DurableToolApprovalChannel` stands in front of the host's `IToolApprovalChannel` (or alone, when it has none): what the permission gate asks about a tool call becomes a persisted question of kind `ToolApproval` (`ToolName`, `ArgsHash` - a digest of the arguments, never their values -, choices `allow`, `allow_for_session`, `deny`) under the id `<TaskKey>#<n>.<q>`. A run with nobody to answer stops on it (`waiting_for_input`, exit 75) instead of having the call refused, and the answer given to `--resume --input` (or `POST /runs/{id}/input`) decides the call when the task is replayed; `allow` (or `y`, `yes`, `oui`, `true`, in any case) allows the call once, `allow_for_session` for the session, and anything else is a denial. A call made outside a task of a checkpointed run is asked of the host's channel, or denied: the gate still fails closed. The answer is matched by the id, then by the kind, the tool and the arguments' hash: an answer whose id now names another call is dropped and the question is asked again, never approving a call nobody saw. `POST /runs/{id}/input` goes through the authorization of the other `/runs` routes.

`CheckpointManager` and `ResumeEngine` (`Orkeon.Application.Services.Checkpointing`) enable saving and resuming the state of crew executions. Useful for long workflows that must survive restarts.

**What the state store holds.** The state store (in memory, JSON files, SQLite, PostgreSQL) keeps the outputs of the tasks and the answers given to a human in plaintext: protect it as you protect the data the run handles (file permissions, database access). The error message of a failed run passes through the log sanitizer before it is persisted, so a quoted secret is masked; task outputs and answers are not, because they are the data the resumed run reads back. A checkpoint rebuilds a structured output only as the type the task declares (or a plain JSON type): any other type name found in the store is refused and the task runs again.

The **execution states** themselves (`ICrewExecutionStateManager`: status, progress, output) can also be persisted in the same state stores (`IStateStore` — in-memory, SQLite via `AddOrkeonSqliteCheckpointing`, PostgreSQL) for recovery after a crash. Opt-in via `AddCrewExecutionStatePersistence(...)` — or the `Orkeon:ExecutionState:Persistence` section, which only takes effect through the `AddOrkeonInfrastructure(IConfiguration)` overload (the shipped runners use the parameterless one, so for them the explicit call is the route); default: in-memory only. See [Opt-in subsystems](../reference/opt-in-subsystems.md).

## Plugin system

`IOrkeonPlugin`, `PluginAssemblyDiscovery`, `PluginLoader`/`PluginLoadContext` and `IPluginRegistry` (`Orkeon.Plugins`) provide a plugin system for extending the framework with custom tools and providers: directory-based discovery through the VFS, isolated loading via a collectible `AssemblyLoadContext`, opt-in DI activation `AddOrkeonPlugins(...)`.

> ⚠️ **Trust boundary**: loading a plugin executes arbitrary code with the host process privileges — no sandbox, and the `AssemblyLoadContext` is not a security boundary. Only load trusted plugins. Details and operating rules: [Plugin system](./plugins.md).

---

> **See also**: [LLM providers](./llm-providers.md) · [Events and CQRS](./domain-events.md) · [Back to index](../INDEX.md)
