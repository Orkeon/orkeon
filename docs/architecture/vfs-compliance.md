> 🇫🇷 [Version française](../fr/architecture/vfs-compliance.md)

# VFS Compliance

Orkeon enforces a **Virtual File System (VFS) only** principle on framework code: all filesystem access must go through `IFileSystemService` so that mount boundaries, access rights, and path validation are respected uniformly. Direct use of `System.IO.File`, `System.IO.Directory`, `FileStream`, `FileInfo`, `DirectoryInfo`, and `FileSystemWatcher` is forbidden in framework assemblies.

This document describes:
- the `Orkeon.Compliance.Vfs` Roslyn analyzer that enforces the rule at build time
- its seven `ORKVFS` diagnostic codes and their severities (the same analyzer also carries `ORKCON001`, see [Console compliance](console-compliance.md))
- the exempt scopes and how to opt out for documented exceptions

## The analyzer

Project: `src/analyzers/Orkeon.Compliance.Vfs/`
Target: `netstandard2.0` Roslyn analyzer, wired into `src/Directory.Build.props` with `OutputItemType=Analyzer`.

The analyzer is applied to every project under `src/` except itself (a `ProjectReference` with `ReferenceOutputAssembly=false`), so violations break the build immediately. `tests/analyzers/Orkeon.Compliance.Vfs.Tests` exercises each rule against compiled snippets.

Calls are judged on their **resolved symbol**, not their spelling: `using static System.IO.File; ReadAllText(p)` trips `ORKVFS001` like `File.ReadAllText(p)` does, and a target-typed `FileStream fs = new(path, …)` trips `ORKVFS003` like `new FileStream(path, …)`.

The same analyzer ships on NuGet as `Orkeon.Compliance.Vfs` (a development dependency with no Orkeon runtime dependency — see the [publication matrix](../reference/publication-matrix.md)), for projects that want the same guard rail. Outside this repository its severities are tuned the standard Roslyn way, in `.editorconfig` (`dotnet_diagnostic.ORKVFS007.severity = none` for a project that does not use `IFileSystemService`).

## Diagnostic codes

| Code | Severity | Detects | Suggested fix |
|---|---|---|---|
| <a id="ork-vfs-001"></a>`ORKVFS001` | Error | Direct call to `System.IO.File.*` | Inject `IFileSystemService` and use `TryReadAllBytesAsync` / `WriteAllTextAsync` / `ExistsAsync` / … |
| <a id="ork-vfs-002"></a>`ORKVFS002` | Error | Direct call to `System.IO.Directory.*` | Use `CreateDirectoryAsync`, `DeleteAsync`, `EnumerateFilesAsync` |
| <a id="ork-vfs-003"></a>`ORKVFS003` | Error | `new FileStream(string …)`, `new FileInfo(string)`, `new DirectoryInfo(string)` | Use `OpenReadStreamAsync`, `OpenWriteStreamAsync`, `TryGetEntryAsync` |
| <a id="ork-vfs-004"></a>`ORKVFS004` | Error | `Path.GetFullPath(…)` (may bypass mount validation) | For user-supplied input, call `ResolveAndValidate` |
| <a id="ork-vfs-005"></a>`ORKVFS005` | Error | `new FileSystemWatcher(…)` | Inject `IVirtualFileSystemWatcher` and consume `WatchAsync` (virtual-path change events) |
| <a id="ork-vfs-006"></a>`ORKVFS006` | Error | `new StreamReader(string)` / `new StreamWriter(string)` (path overloads) | Open via `OpenReadStreamAsync` / `OpenWriteStreamAsync` and wrap the returned `Stream` |
| <a id="ork-vfs-007"></a>`ORKVFS007` | Error | A nullable `IFileSystemService?` field or parameter | Inject `IFileSystemService` as a required, non-nullable dependency |

All diagnostics are defined in `src/analyzers/Orkeon.Compliance.Vfs/DiagnosticDescriptors.cs` and emit a stable help link ending in `#ork-vfs-00N` — the anchors in the Code column above are those targets.

## Exempt scopes (path-based)

The analyzer skips file paths that match its allowlist (`SystemIoUsageAnalyzer.IsExemptByPath`). It is intentionally narrow — folder-wide blank checks were replaced by an explicit per-file allowlist so a *new* file under the same folder is **not** silently exempted.

Folder exemptions (`s_exemptFolderSegments`):
- `/core/Orkeon.Domain/FileSystem/` — VFS public contracts (the abstraction itself)
- `/core/Orkeon.Infrastructure/FileSystem/` — VFS implementation (disk/fake/watcher)
- `/tests/` — fixtures rely on `DiskBackedFileSystemService` and real disk
- `/examples/` — out of framework compliance scope

Per-file exemptions (`s_exemptFileSuffixes`) — each carries inline `EXCEPTION-…` / `OUT-OF-SCOPE` markers:
- `Sandbox/SandboxSession.cs` — mounts registered before DI (`EXCEPTION-BOOTSTRAP`)
- `Sandbox/HostProcessRunner.cs`, `Sandbox/DockerSandbox.cs` — host-binary probing (`OUT-OF-SCOPE`)
- `Security/PathValidator.cs` — symlink/realpath resolution is its core job

Every other legitimately-raw file relies on a narrow `[SuppressVfsCompliance]` at the use site rather than a path exemption (see the ratified permanent exceptions below).

## Opt-out: `[SuppressVfsCompliance]`

For documented exceptions that do not match a path-based exemption, apply the attribute declared in `src/core/Orkeon.Domain/Attributes/SuppressVfsComplianceAttribute.cs` (namespace `Orkeon.Compliance.Vfs`). The analyzer matches it by its full name, not by assembly, so a project that does not reference `Orkeon.Domain` declares its own `internal` copy — `Orkeon.Hosting.Aspire` and `Orkeon.Interop.AgentCli.Relay` do:

```csharp
[Orkeon.Compliance.Vfs.SuppressVfsCompliance("EXCEPTION-BOOTSTRAP: provisions the physical directory the /sandbox mount points at")]
internal sealed partial class SandboxSession { … }

[SuppressVfsCompliance("OUT-OF-SCOPE: probes external toolchain (esbuild) binary location, not a VFS mount.")]
internal string ResolveBinary() { … }
```

Placement:
- **Assembly** — broad opt-out for a whole project (use sparingly, prefer a narrower scope).
- **Class / struct** — opt out every member of a type (e.g. a bootstrap class such as `RunnerHost`).
- **Method / constructor / property / field** — narrowest scope.

The `reason` argument is mandatory and should name the audit category it belongs to:
- `EXCEPTION-BOOTSTRAP` — runs before VFS mounts are registered.
- `EXCEPTION-WATCHER-BRIDGE` — adapter that wraps `System.IO.FileSystemWatcher` to implement an Orkeon watcher port.
- `OUT-OF-SCOPE` — host-level probing (SDK install path, system binary discovery) that never targets a VFS mount.

`EXCEPTION-BACKCOMPAT` and `EXCEPTION-OBSOLETE` are not accepted categories: every tool or service
takes a non-nullable `IFileSystemService` (a nullable one trips `ORKVFS007`).

Any new class of exception should first be captured in the VFS compliance audit (the maintainers' archive, `audit-vfs-compliance-*`) before a suppression is added.

### Ratified permanent exceptions

These accesses cannot go through the VFS by nature and are **permanently** allowed via the inline `[SuppressVfsCompliance]` markers above (or the path allowlist):

| Area | Location | Category | Why |
|---|---|---|---|
| VFS implementation | `Domain/FileSystem/*`, `Infrastructure/FileSystem/*` | (the abstraction) | It *is* the VFS |
| Bootstrap (pre-DI) | `SandboxSession`, ConsoleApp `Cli*MountBootstrapper`, `Hosting/Runner*`, `Hosting/CrewMountDeclarations` (pre-reads a crew's `mounts:` block), `Hosting/Runs/RunHistoryServices` (the history store's own view of the `/runs` mount) | `EXCEPTION-BOOTSTRAP` | Read appsettings + mount before the VFS exists. Covers *provisioning* a mount, never exposing a physical path as a virtual one — see [ADR-008](../adr/ADR-008-virtual-paths-are-the-only-currency.md) |
| Host probing | `DockerSandbox`, `HostProcessRunner`, `ProcessGitDiffProvider`, `Tools.Code/ShellCommandTool` | `OUT-OF-SCOPE` | Discover `docker`/`dotnet`/`git` on PATH, never a mount |
| Trusted CA bundle | `AgentCommunication/A2ASecurityHandlerFactory`, `AgentCommunication/HttpRequestAuthenticator` | `OUT-OF-SCOPE` | Load a trusted CA certificate from a host path, never VFS-mounted user data |
| Toolchain | `Scripting/Toolchain/EsbuildTranspiler.cs` | `OUT-OF-SCOPE` | Locates the `esbuild` binary + transpile temp files; host toolchain |
| Toolchain (type check) | `Scripting/Toolchain/TscTypeChecker.cs` | `OUT-OF-SCOPE` (locating `tsc`), `EXCEPTION-BOOTSTRAP` (the scratch folder) | `tsc` is an external process that reads and prints physical paths, so the checker writes a scratch folder (typings roll-up, tsconfig, copies of the script and of its imported modules with the `orkeon-script` pragma blanked) under the temp directory, outside the VFS and unmounted: nothing in the framework reads it back. Every path of the compiler's output and of a failure message is mapped to its virtual path before display; the folder is deleted at the end, also on cancellation |
| Host applications (pre-DI) | `orkeon-host` (`CrewHostService`, `HostCrewMounts`, `HostStartup`, `Files/HostFilesStartup`, `Files/ConversationStore`), `Hosting/CrewDirectoryLayout`, the `orkeon` entrypoint (`Orkeon.Scripting.Cli`, assembly-wide), the REPL's `Program` | `EXCEPTION-BOOTSTRAP`; `OUT-OF-SCOPE` (probing an operator-supplied path) | Validate or classify operator-supplied crew, script and settings paths before any mount exists; make and list the conversations' folders, which `/inbox` and `/outbox` are then mounted on |
| Host applications (other) | `Hosting/McpCrewToolHost` (crew paths typed on the command line); `Hosting/InstallChannelReader` (the packaging marker in the executable's install directory), `Host/Files/CrewFileFolders` (compares the folders two operator mounts lead to, opens nothing), `Hosting.Aspire/OrkeonResourceBuilderExtensions` (an AppHost composes host paths for the processes it launches) | `EXCEPTION-BOOTSTRAP` (`McpCrewToolHost`), `OUT-OF-SCOPE` (the others) | Before any VFS exists, or outside every mount |
| Tool bridge scratch | `Hosting/ToolBridge/ToolBridgeScratch.cs` | `EXCEPTION-BOOTSTRAP` | Creates, fills, reads and removes the scratch folder of one bridged call, around the mounts that present it |
| Operator shell | `Cli.Commands.Scripting/Shell/ProcessOperatorShellRunner.cs` | `OUT-OF-SCOPE` | Probes `PATH` for the `setsid` binary |
| Build validation | `Analysis/Core/Editing/DotnetBuildValidator.cs` | `OUT-OF-SCOPE` | Probes the host for the project that owns an edited file |
| Shell confinement | `Tools.Code/Confinement/` (`BubblewrapProbe`, `SeatbeltProbe`, `ContainerDetector`, `WslInterop`), `Tools.Code/Sessions/` (`PosixShellSession`, `SeatbeltShellSandbox`, `AppContainerShellSandbox`, `Windows/AclGrants`, `Windows/AclIsolation`, `Windows/ShellSessionLedgerStore`, `Windows/WindowsShellSession`) | `OUT-OF-SCOPE` (probes, scratch folders, `PATH` lookup); `EXCEPTION-BOOTSTRAP` (AppContainer TEMP folder, ACLs, session ledger) | Find `bwrap`, `sandbox-exec`, a container's markers or WSL; read the physical paths the VFS already resolved to build the kernel's view of the mounts; provision the OS-level view of a confined session below the VFS. The confined process, not the framework, uses them |
| Browser engines | `Tools.Web/Chromium/` (`ChromiumEngine`, `ChromiumProfile`), `Tools.Web/Firefox/` (`FirefoxEngine`, `FirefoxProfile`), `Tools.Web/Obscura/ObscuraEngine`, `Tools.Web/Safari/SafariEngine` | `OUT-OF-SCOPE` | Probe the host for the browser program; the browser's own profile folders sit outside every mount, and the browser, not the framework, reads and writes there |
| agent-cli provider | `Interop.AgentCli/Process/AgentCliProcessLauncher.cs`, `Interop.AgentCli.Relay/Program.cs` | `OUT-OF-SCOPE` | The agent CLI is a process of the user's machine: its prompt file, socket, working folder and the relay's scratch folder are its own, never a mount of the run |
| Forge | `Forge/ForgeFiles.cs`, `Forge/ForgeScheduleAdapters.cs`, `Forge/UseCases/UseCaseLocalModel.cs` | `OUT-OF-SCOPE`; `EXCEPTION-BOOTSTRAP` (`ForgeFiles`, the forge's mounts) | Provisions the mounts the forge's file system is made of; moves, renames and sets the mode bits of paths the forge's `IFileSystemService` already resolved and validated (the service's move always overwrites, and it has no directory rename and no mode bits); writes, reads and deletes systemd user units in the operating system's own unit directory; probes the tool's install directory for packaged model files |
| Security primitive | `Security/PathValidator.cs` | (allowlist) | symlink/realpath resolution is its job |
| Watcher bridge | `Analysis/.../FileSystemWatcherCodebaseWatcher.cs` | `EXCEPTION-WATCHER-BRIDGE` | Adapts `System.IO.FileSystemWatcher` to `ICodebaseWatcher` |
| RaggableTree probe | `Analysis/Core/FileSystemDiscoverer.cs` (diagnostic probe only) | `OUT-OF-SCOPE` | The *batch discovery itself* runs on `EnumerateFilesAsync`; the probe deliberately counts physical entries to distinguish "VFS yielded nothing" from "disk empty" |
| SQLite persistence | `SqliteMemoryProvider`, `SqliteStateStore` | governed | The engine needs a real path; the `Data Source` is resolved via `ResolveAndValidate` before reaching the driver |

## Adding a new tool or service

1. Declare a **required, non-nullable** constructor parameter of type `IFileSystemService` and inject it via DI (a nullable one trips `ORKVFS007`). Validate it with `ArgumentNullException.ThrowIfNull`.
2. Work in virtual paths (`/workspace/...`, `/output/...`, `/tmp/...`).
3. Never add a `string`-path `System.IO` fallback. There is no back-compat ctor — DI is the only construction path.
4. If you need to enumerate, stream, copy, or watch, use the dedicated `IFileSystemService` methods rather than the equivalent `System.IO` primitives (including `StreamReader`/`StreamWriter` — wrap a `Stream` from `OpenReadStreamAsync`/`OpenWriteStreamAsync`, never a path).

## Mounts, rights and visibility

`IFileSystemService` (`Orkeon.Domain.FileSystem`) is the whole surface a component needs:
`ResolveAndValidate` (virtual → physical, checked against a required `FileAccessRights`),
`ToVirtualPath`, `GetAvailableMounts`, `EnumerateFilesAsync`, `ExistsAsync`,
`GetEntryKindAsync`, `TryGetEntryAsync`, `TryReadAllTextAsync` / `TryReadAllBytesAsync`,
`OpenReadStreamAsync`, `WriteAllTextAsync` / `WriteAllBytesAsync` / `AppendAllTextAsync`,
`OpenWriteStreamAsync` / `OpenAppendStreamAsync`, `CreateDirectoryAsync`, `DeleteAsync`,
`CopyAsync`, `MoveAsync` (an atomic rename on one volume in the disk service; a copy then a delete by default), and the `WorkingDirectory` and
`WriteDirectory` properties. Change notifications come from the separate `IVirtualFileSystemWatcher`.
`AddOrkeonFileSystem(configuration)` registers both.

A mount is declared as a string — `[<ulid>|]<physical>:<virtual>:<rights>[;<subpath>:<rights>…]`:

- `<virtual>` must start with `/`; a physical path containing `:` or `;`, or ending with a
  backslash, is quoted (`"C:\src\":/workspace:ro`).
- `<rights>` is `ro` (`FileAccessRights.ReadOnly`), `rw` (`ReadWrite` = Read, Write, Create,
  Delete) or `rwnd` (`ReadWriteNoDelete`); each `;<subpath>:<rights>` overrides the rights of a
  subtree.
- The optional 26-character ULID before `|` identifies the entry — see the
  [configuration reference](../reference/configuration.md).

`FileAccessRights` is a flags enum (`Read`, `Write`, `Create`, `Delete`); every operation
states the right it needs and the registry refuses the call when the mount (or the subtree
override) does not grant it. `MountVisibility` is `AgentFacing` (the default, listed by
`GetAvailableMounts` and in the agent prompt) or `Internal` (below).

A symbolic link or a junction is judged by where it leads. By default a link that leaves the
mount it is reached through is refused, even when another mount holds its target. A registry
whose mounts one owner holds entirely sets `FileSystemRegistry.MountsShareOneTrustDomain`: a
link from one of its mounts into another is then followed, and the mount it lands in judges the
access too (its rights on that place must grant the right asked; its reserved folder and its
visibility apply), so a link never reaches more than both mounts allow. A target under no mount
is refused either way. The forge's own file system over the host's drives sets it; a registry
whose mounts are handed to agents never does. `FileSystemRegistry.FindUnmountedRealPath` gives
the real location of a virtual path a mount holds when a link takes it under no mount: what a host that mounts on demand
mounts next. It checks no right.

When `CopyAsync` copies through streams (between two mounts, or with an internal one), the copy
keeps the source's Unix permission bits (read, write and execute for owner, group and others),
never its set-user-id, set-group-id or sticky bit, on a new file and on an overwritten one, as
`File.Copy` does. A target file system or owner that refuses the mode change (a FAT, exFAT or
CIFS volume, a file another user owns) leaves the mode the file has, and the copy completes.

## Working directory and relative paths

The registry holds one **working directory** (`FileSystemRegistry.WorkingDirectory`, exposed as
`IFileSystemService.WorkingDirectory`): the directory a host designated with
`SetWorkingDirectory(virtualPath)` (an absolute path inside an agent-facing mount, without `.` or
`..` segments) while its mount is registered, else `/workspace` when an agent-facing mount claims
it, else none. The runners designate it from `Orkeon:FileSystem:WorkingDirectory`, else take
`/workspace`, else `/output`; a per-execution registry (`ScopedMountComposition`) keeps
the boot one while it still mounts it.

- A file tool (`file_read`, `file_write`, `edit_file`, `glob`, `grep`, `directory_read`,
  `directory_search`, `count_pattern`, the `node_*` tools, `edit_batch`, and the data tools
  `csv_reader`, `docx_reader`, `docx_writer`, `xlsx_reader`, `xlsx_writer`, `pdf_reader`,
  `xml_parser`) resolves a **relative path**
  against the agent's `working_root` when it has one, else against the working directory
  (`WorkingDirectoryResolver.Absolutize`): `src/./lib/../stats.js` becomes
  `/workspace/src/stats.js`, every later call addresses that path, and the response echoes it. The path is made absolute
  **before** the mount check and the root guard, so `../p2/x` from a root `/workspace/wt/p1` is
  refused as outside the root. With no working directory a relative path is refused.
  `structural_search` and `structural_rewrite` (`paths`), `txt_search` and `mdx_search` (`path`)
  resolve the same way, and every tool of this list, `node_outline` and `node_read` included,
  refuses a path outside the agent's root before any I/O.
- An empty `path` is refused with
  `path is required: the absolute path of the file, e.g. /workspace/src/stats.js`.
- A path that starts with no mount is refused with the shape of an address:
  `No mount found for virtual path 'x': a path starts with a mount: /workspace/src/stats.js. Available mounts: ...`.
- `shell_command` without `working_directory` runs in the agent's root, else in the working
  directory; a relative `working_directory` resolves the same way. It never falls back to the
  first mount that grants the rights: with mounts but no
  working directory the call is refused and names the mounts. The relative `working_directory` is
  made absolute before the root guard, so `../p2` from a root `/workspace/wt/p1` is refused.
- A **write directory** (`FileSystemRegistry.WriteDirectory`, `IFileSystemService.WriteDirectory`)
  takes a writing `shell_command` that names no `working_directory`, runs under no agent root, and
  whose working directory is refused for its rights alone. A writing command (any command but the
  read-only allowlist) needs every right on its working directory: read, write, create and delete;
  a read-only `/workspace`, as in `orkeon forge`, lacks them. Any other refusal (no mount, a
  traversal, a path the runtime reserves, the path validator) is reported as is. It is the
  directory designated by `Orkeon:FileSystem:WriteDirectory` (`SetWriteDirectory`, an absolute path
  without `.` or `..` segments whose effective rights, subtree overrides included, grant Write in
  an agent-facing mount, else the host refuses to start), else `/output` when an agent-facing mount
  grants Write there, else none. It never comes from the order of the mounts. Nothing changes when
  the working directory grants every right (a `/workspace` mounted read-write); under an agent root
  there is no fallback; with no write directory the refusal names the option. The file
  tools' relative paths still resolve against the working directory only.
- A per-execution registry carries the boot working and write directories forward
  (`WorkingDirectoryDesignation.CarryForward`) while it still mounts them; the `orkeon forge`
  trial (`ForgeTrialScope.Compose`) goes through it too, else it takes its own `/workspace` or
  `/output`.

## Agent working root vs mount

An agent may declare a `working_root` (YAML; `AgentBuilder.WorkingRoot(string)`; `.workingRoot(path)` on a
script agent of `.ork.ts`): a virtual path
such as `/workspace/.orkeon/worktrees/x` that must lie under a mount, else the run is refused at
start with an error naming the root. It is an intersection with the mounts, never an extension:

- file tools (`FileToolBase.ResolveVirtualPath`, through `AgentRootGuard`) refuse, before any I/O,
  a path on the same mount that lies outside the root; other mounts (`/output`, `/tmp`) keep their
  own rights;
- `shell_command` refuses a working directory or a path argument outside the root, defaults its
  working directory to the root, and narrows its sandbox's confined paths to it (plus, when the
  root is a linked git worktree, the git dirs it commits through:
  [Shell confinement](security.md#shell-confinement));
- a refusal reuses the VFS denial shape: physical paths are redacted.

A script agent's root holds every tool its body runs. `ctx.llm.act` and `ctx.tools` run as the agent.
The global `tools` namespace cannot tell which agent calls it, so it follows the open agents' root while
they share one and refuses the call when agents with different roots run at once: a body that runs beside
others calls `ctx.tools`. A child started by `spawn_agent` or `ctx.spawnBackground` without a root of its
own runs under its parent's, and so does each later `crew.send` to that instance.

Absent, nothing changes: the mounts alone confine the agent.

## Agent file-system scope

An agent may also declare a `filesystem:` list (YAML; `AgentBuilder.FileSystem(...)` in C#;
`.filesystem([...])` on a script agent of `.ork.ts`): the only virtual paths its tools may touch. An entry
is a path, or `{path, access}` with `access` one of `ro`, `rw`, `rwnd`:

```yaml
agents:
  writer:
    filesystem:
      - /workspace/docs                 # the mount's own rights there
      - path: /output/report
        access: rwnd                    # narrowed to read-write, no delete
```

- The rights come from the mount: an entry selects and narrows (an intersection), never extends. An entry
  under no mount, or an `access` the mount does not grant there (its sub-path overrides included), refuses
  the run at start with an error naming the agent and the entry; so do a relative path, a `..`, an
  entry declared twice and an entry whose access grants no right. An empty list is refused at load.
- A declared scope is exhaustive: during the agent's tool calls, the file system refuses every path outside
  it on every mount, in its usual denial shape (`Access denied for '<virtual path>'`), naming the agent and
  its scope and no other mount. The check sits in `FileSystemService.ResolveAndValidate`, before the
  mounts', so every tool that goes through the VFS is held: the file tools, `list_mounts` (which lists the
  scope's entries with the rights in force there), `glob`/`grep`, the search, PDF and RAG tools, the e-mail
  and drive attachments. A path the scope grants but a mount refuses is denied in the same shape, naming
  the scope, never the run's other mounts. `shell_command` binds the scope's entries alone in its sandbox,
  each with the rights in force there.
- A checked path is read as the host reads it, and when that reading is ambiguous the scope grants only
  what every reading grants. Off Windows a backslash is part of a name (`/output/notes\x.md` is the file
  `notes\x.md` of `/output`), save right after a mount root, where the registry takes it as a separator.
  The most specific entry is also sought without case and without trailing dots or spaces in a segment,
  so a case-insensitive host (`/output/REPORT`, or `/output/report.` on Windows) never gets more than that
  entry grants. The scope may so refuse a path a case-sensitive host would allow, never the reverse.
- A listing under a scope (`directory_read`, `glob`, `grep`, any enumeration of the VFS) gives only the
  entries a read would allow, each checked against the scope and the mount's sub-path overrides. A
  recursive delete is refused before anything is removed when an entry below the directory withholds
  `Delete` (`/output` rw, `/output/report` ro).
- The semantic-graph tools read an index another run may have filled: during a scoped call they leave
  out every node whose file the scope does not let the agent read, and whatever names one (an edge, a
  call path, a cycle, a search hit, a complexity or centrality entry, a symbol's source, cached or not). A
  monorepo or package node (a directory) stays visible on the way to an entry of the scope; a node without
  a virtual path (an external symbol, a node of a Firefox page outline) is kept. `rag_ingest` judges every
  source that is not a web address, whatever its spelling (relative, backslashed, Windows-rooted).
  `start_job` writes its job log under `jobs/` of a place the scope lets the agent write (`/output/jobs`
  first), else is refused with the scope named.
- Only the agent's tool calls are held. The framework's own I/O during the run (memory, knowledge,
  output files, manifests) is not the agent's and keeps the mounts' rights.
- A child started from a scoped agent's tool call (`spawn_agent`, a delegated task, `ctx.spawnBackground`,
  a later `crew.send` to that instance) runs under its parent's scope; its own `filesystem:` can only
  narrow it, and an entry outside the parent's scope or above its rights refuses the child's run. A child
  that declares none holds its parent's rights under its own agent name, which its denials and its prompt
  name.
- In `.ork.ts`, `ctx.delegate` hands the caller's scope down as `delegate_work_to_coworker` does (the delegated
  agent's working root stays its own). A run the script starts itself while agents run (`crew.run`,
  `crew.runAgent`, `crew.runStream`, a sub-crew's) takes the open attempts' scope, and is refused when
  their scopes differ; `tools.*` from code is held the same way. Scopes are compared by what they grant,
  the parent chain included. An agent's `onAgentStart`/`onAgentStop` hooks run their tools under the
  agent's working root and scope, a crew hook under the first agent's; a lifecycle hook whose agent scope
  the mounts refuse is not run, and a warning says why. `rag.ingest` called from a scoped body expands its
  globs under the scope and refuses a source outside it.
- With a `working_root`, the root must lie inside the scope (else the run is refused): the scope says
  what the agent may touch, the root where it works by default and where relative paths resolve. Set both
  to give a scoped agent a default directory.

Absent, nothing changes: the mounts (and the `working_root`, if any) alone confine the agent.

### The file system in the prompt

An agent with a file-system tool (`IBaseTool.UsesFileSystem`: the file tools `file_read`, `file_write`,
`edit_file`, `directory_read`, `directory_search`, `glob`, `grep`, `count_pattern`; the document tools `csv_reader`,
`docx_reader`, `docx_writer`, `xlsx_reader`, `xlsx_writer`, `xml_parser`, `pdf_reader`, `json_tool`; the search
tools `txt_search`, `mdx_search`, `pdf_search`; `rag_ingest`; the attachment tools `chat_attach` and
`email_save_attachment`; `email_parser`, `email_send`, `email_draft`; `drive_download`, `drive_upload`;
`image_generation`, `browser`; the code-graph tools `index_codebase`, `incremental_reindex`, `node_read`,
`node_outline`, `node_ensure`, `node_insert`, `node_replace`, `edit_batch`, `structural_search`,
`structural_rewrite`; `list_mounts`, `shell_command`) gets a `## File system` section in its system prompt: its scope's entries, else the
run's agent-facing mounts (internal ones never), each with its rights and sub-path overrides, sorted by
virtual path so the prompt is the same from run to run; then its working root, or the directory relative
paths resolve against (said to lie outside the scope when it does, so that the agent writes every path
in full). `announce_mounts: false` turns it off, for one agent or, at crew level, for
every agent that does not set its own (`AgentBuilder.AnnounceMounts(false)`, `.announceMounts(false)`). A
script agent's `ctx.llm.act` prompt is the script's own and carries no such section: the body reads it as
`ctx.fileSystem.prompt` (the same text, `""` when no path is visible, when the agent has no file-system tool or
when it sets `.announceMounts(false)`) and places it where it wants (`AgentFileSystemPrompt.Render` renders it for
both shapes).

## Internal roots and privileged access

A runner mounts a few roots for itself as **internal** mounts (`Orkeon:FileSystem:InternalMounts`,
`MountVisibility.Internal`): `/llm-logs` (the `--llm-log` exchange files), `/sandbox` (where the
code sandboxes stage what they run), `/state` (the checkpoint store), `/runs` (the run history),
`/llm-mock` and `/llm-cassette` (`--llm-mock`, `--llm-record`/`--llm-replay`), `/credentials` (the OAuth tokens of the e-mail, drive and chat accounts —
mounted only when an OAuth account of one of these families is declared) and `/credential-files` (the folder of each
certificate or federated token file of a chat application account, mounted **read-only**, one subfolder per folder,
`/credential-files/<16 hex of the SHA-256 of the directory path>`, only when such an account is declared or, in `orkeon-host` with `Orkeon:Host:Files` on, when the Teams channel names a certificate); the REPL mounts these last two as a runner does. The registry refuses an internal mount to every
ordinary caller and reports it like a path that does not exist, so no agent-facing tool can reach
or even name one ([ADR-008](../adr/ADR-008-virtual-paths-are-the-only-currency.md)). The few
components that must write there ask DI for `PrivilegedFileSystemAccess` by name: the exchange
logger, the code sandboxes and the token stores (`FileSystemEmailTokenStore`,
`FileSystemDriveTokenStore` and `FileSystemChatTokenStore`, which the runner host registers over
`/credentials/email`, `/credentials/drive` and `/credentials/chat`) and `ChatCredentialFile`, which reads the
certificate or federated token file of a chat application account, or the certificate of the host's Teams channel, under `/credential-files`, again for each token. They still go through the VFS. The only raw
`System.IO` on that path is the runner creating the physical `credentials` directory and its
`email`, `drive` and `chat` subdirectories (owner-only on Unix), and checking that the folder of a credential file exists, before any mount exists — `Hosting/Runner*` bootstrap,
an already-ratified `EXCEPTION-BOOTSTRAP` scope, not a new category. `orkeon run` refuses a user
mount claiming one of these roots (`EnsureReservedRootsAreFree`, `/state` and `/runs` included);
every other entry point refuses the roots it reserves for itself (`/crew` and `/sandbox` for
`--list-tools` and `mcp serve`), and all of them refuse `/credentials` and `/credential-files` (or any path under them), whatever the accounts.
`orkeon-host` with `Orkeon:Host:Files` on reserves `/inbox` and `/outbox` too (and any path under them), which are agent-facing, one pair per conversation; every other runner takes a mount there.

An internal mount closes its physical folder to the agents, whatever other mount holds it. So the folder
of a credential file must be a folder of its own: when it is the working directory, a folder mounted for
the agents or a folder that holds one, the host does not mount it, warns at start ("Keep it in a folder of
its own.") and that account, or the Teams channel for its files, cannot sign in. The whole folder is mounted, read-only, and only privileged
components reach its other files. Links are followed inside it (the Kubernetes projected-token layout
`token -> ..data/token` works); a link that leaves the folder is refused.

## Per-scope mounts (ambient mount override)

The mount set is a boot-time singleton: `AddOrkeonFileSystem` builds one `FileSystemRegistry` from
`Orkeon:FileSystem:Mounts`, and `IFileSystemService` is a singleton over it. That is correct for a
single-tenant runner, but a host that runs many crews in one process (e.g. a run engine driving a
different profile per run) needs to give **one execution flow its own mounts** without disturbing the
others.

`IFileSystemService` cannot become DI-scoped for this: dozens of singletons inject it, so a scoped
lifetime would be a captive dependency. Instead, per-scope mounts are provided by an **ambient
override** — `IFileSystemScope` (registered as a singleton, backed by `AsyncLocal<FileSystemRegistry?>`,
`AsyncLocalFileSystemScope`). The singleton `FileSystemService` reads it **per operation**: it resolves
against the ambient registry when an execution flow has entered one, and against the boot registry
otherwise. `AsyncLocal` isolates the value per asynchronous control flow, so concurrent runs never see
each other's mounts, and a host that never enters a scope keeps byte-identical behavior.

```csharp
// Inside a run scope: install this run's mounts for this async flow only.
var granted = grantedMountStrings.Select(FileSystemMount.Parse).ToList();
using var registry = ScopedMountComposition.ForExecution(bootRegistry, granted);
using var _ = fileSystemScope.Enter(registry);          // restored on dispose (nesting supported)

// Every IFileSystemService call on THIS async flow now resolves against `granted`;
// other concurrent runs continue to see the boot mounts.
```

**Compose, never hand-build.** Entering a scope REPLACES the mount set — `ActiveRegistry` is
`scope?.Current ?? boot`, never a union — so a registry built from one execution's own folders
alone takes the **whole** boot set down with it for the length of that flow. `ForExecution`
therefore carries the boot mounts forward and lets the execution's own **shadow** them at the
virtual paths they claim; substitution rather than addition is the point of the mechanism, since
two crews each granted `/output` over different folders is exactly what one flat registry cannot
express.

Both halves of the boot set have to survive, for different reasons. The **Internal** ones
(`RunnerVirtualRoots`: `/llm-logs`, `/sandbox`, `/state`, `/runs`, `/credentials`, `/credential-files`, …) are a confidentiality matter: dropping them stops
exchange logging, both code sandboxes and the e-mail token store resolving, and it drops
`IsUnderInternalMountUnsafe`, the check that stops any of them gaining a second, agent-reachable
address through one of the execution's own mounts. The **agent-facing** ones are just as load-bearing: `orkeon-host` mounts each hosted
crew's directory under `/crews` and then loads the crew *by that virtual path, from inside the
scope*. A registry composed of the execution's own mounts alone would leave the crew unreachable, and
`ExistsAsync`, which swallows the denial, would surface it as a generic run failure.

**Who enters one today.** `orkeon-host` is the one shipped runner host that does, once per
hosted crew, from `Orkeon:Host:Crews:*:Mounts` — so two hosted crews may each address their own
`/output` over different folders, which the single flat boot registry cannot express. The `orkeon forge` trial (`ForgeTrialScope`) enters one too, over its trial folders. `orkeon bridge serve` enters one per bridged call, over the call's scratch folders and its own internal mounts only — on purpose, it does not carry its agent-facing mounts forward ([Tool bridge](security.md#tool-bridge)). Every other
runner keeps the boot mounts: one process per launch makes the question moot for them.

The guards apply to scoped mounts exactly as to boot mounts, because they run per operation over
whichever registry is active: the registry enforces mount rights + path-traversal containment, and
`IPathValidator` independently enforces the workspace-root / blocked-path / extension checks
(`PathSecurity:DefaultWorkspaceRoot`, `AdditionalAllowedDirectories`). A folder granted in
`Orkeon:Host:Crews:*:Mounts` is an entry of the daemon: it is readable wherever it lies, without
`--allow-external-mounts`. The caller owns
the scoped `FileSystemRegistry`'s lifetime (`Enter` does not dispose it — dispose it yourself, as above).

## CI behaviour

All seven diagnostics (`ORKVFS001`–`ORKVFS007`) are **errors**, so CI blocks any merge that reintroduces `System.IO` file access, a string-path `StreamReader`/`StreamWriter`, a `Path.GetFullPath` on user input, or a nullable `IFileSystemService` in framework code without a justified `[SuppressVfsCompliance]` attribute.
