# The forge as a library

`Orkeon.Forge` is the forge (`orkeon forge`, see [Forge a team from a need](../getting-started/forge-a-team-from-a-need.md))
and the use-case gallery (`orkeon usecases`) as a NuGet package. A .NET host that is not the `orkeon` tool
(a service, an IDE backend, a desktop shell) runs the same forge in-process, on its **own** LLM providers,
secrets and logging, and gets typed results instead of an exit code and printed lines.

> **Experimental** (`ORKEXP011`, see [experimental APIs](../reference/experimental-apis.md)): the surface may
> change in a minor release. Behaviour of `orkeon forge` and `orkeon usecases` is unchanged by the move. The
> event vocabulary the forge publishes (`Orkeon.Constants.Protocol.ForgeEventKinds`) is not experimental: see
> [the stability policy](../reference/stability.md).

```bash
dotnet add package Orkeon.Forge     # depends on Orkeon, Orkeon.Scripting and Orkeon.Tools
```

## Running a cycle

```csharp
#pragma warning disable ORKEXP011
using Orkeon.Forge;

var workshop = new ForgeWorkshop(new ForgeWorkshopOptions
{
    Workspace = workspacePath,                 // absolute
    EngineHosts = new MyEngineHostFactory(),   // your IForgeEngineHostFactory
});

ForgeOutcome outcome = await workshop.ComposeAsync(
    new ForgeComposeRequest { Need = "Summarise the weekly sales report", Auto = true },
    new ForgeConversation
    {
        Events = new JsonLinesForgeEventSink(output),   // a TextWriter
        User = new MyUserChannel(),                     // your IForgeUserChannel: a design cycle needs one
    },
    cancellationToken);
```

`ForgeWorkshop` carries the forge's verbs: `ComposeAsync` (the cycle: brief, composition, trial, verdict),
`PromoteAsync`, `RenameAsync`, `ReopenAsync`, `ScheduleAsync` and `RephraseAsync` (the need restated by the
model), each taking an optional `CancellationToken` last; and two synchronous reads, `ListSessions` and
`ReadSession`. Each answers a typed value, never an exit code to parse:

- `ForgeOutcome`: `Succeeded`, `ExitCode` (the codes `orkeon forge` returns: `ExitSuccess` 0, `ExitRefused` 1,
  `ExitFailed` 2, `ExitCancelled` 130), `Stop` (why the cycle stopped), `Message`, and the `Session` it touched
  (`ForgeSessionSummary`).
- `ForgeSessionSnapshot` (from `ReadSession`, null when no session has that slug): the session as it is on disk,
  with its `ForgeBudgetSnapshot` and its transcript (`ForgeTranscriptTurn`), so a host draws a session without
  parsing files.
- `ForgeRephraseOutcome` for `RephraseAsync` (`Text`, or `ErrorCode` and `Message`).

### Refusals, failures and cancellation

The verbs do not throw for what they can describe; they end with an outcome:

- A refusal is `ExitRefused` (1): an invalid request, a setting the engine host refuses
  (`ForgeEngineHostRefusedException`, `FORGE-SETTINGS-REFUSED`; the `MountWarnings` it carries go out as
  `FORGE-MOUNT-AMBIGUOUS` warnings before the refusal), a path the host's file system does not map. A path outside
  the mounts is refused before anything is written: `ComposeAsync` emits `FORGE-PATH-OUTSIDE` and closes the stream
  with `session.finished` (`failed`) before any session is opened; `PromoteAsync` emits `FORGE-PROMOTE-FAILED` then
  `session.finished`, the session left Ready; `ReopenAsync` and `ScheduleAsync` emit `FORGE-TEAM-UNREADABLE`. A
  workspace outside the mounts, or an access the mounts deny on the way, is `FORGE-PATH-OUTSIDE` for every verb,
  followed by `session.finished` (`failed`) for the verbs whose stream ends with it. A session slug that is rooted,
  holds a separator, or is `.` or `..` names no session.
- Anything unforeseen is `ExitFailed` (2), with its sentence as `Message` and as a notice.
- A cancelled token, or a user channel that closes mid-question, is `ExitCancelled` (130); a cycle's session is
  saved and resumable.

`ListSessions` and `ReadSession` are not verbs: a workspace outside the host's file system makes them throw
`FileAccessDeniedException`.

## The host-services seam

The forge needs an engine: LLM providers, secrets, RAG, logging. It does not build one, the host does,
through `IForgeEngineHostFactory`:

- `Create(ForgeEngineHostRequest)` returns an `IForgeEngineHost`: its `Services` (an `IServiceProvider`),
  `HasLanguageModel`, and the `MountWarnings` the host noticed. The request names the `Purpose` (`Cycle` or
  `Rephrase`), the `MountPlan` the forge computed (`/workspace`, `/forge`, `/output` and the confirmed folders;
  empty for a rephrase) and an `AddForgeServices` callback the host applies to its service collection once, while
  it builds its container.
- `IsScriptToolchainAvailable()` and `LauncherSettingsPath` say whether the scripts can be bundled and
  where the launcher settings live.
- A host that cannot serve a request throws `ForgeEngineHostRefusedException`; the forge turns it into a
  refused `ForgeOutcome` (exit code 1). With `Reported` set, the host has already told the user: the forge emits no
  `error`, only the closing `session.finished`.

### What `Services` must hold

For a cycle the forge resolves:

- **required**: `ILoggerFactory`, `IConfiguration`, `IFileSystemService` (the agents' file system on the
  request's `MountPlan`), `ICrewFactory`, `ICrewOrchestrationService`, `ICrewDefinitionLoader` (a YAML crew's
  trial), `IPathValidator` (a cycle that runs its trial, `Dry` false), `IDecisionModel` (when the decision circuit
  is on), and what `AddForgeServices` registers;
- **used when present**: `ILlmProvider`, `ILlmProfileRegistry`, `IPermissionGate`, `ILlmDeltaSink`,
  `IToolInvocationPipeline`, `IConversationPruner`, `ISystemOnePicker`, `DecisionCircuitOverride`, and
  `IFileSystemScope` with `FileSystemRegistry` (without both, the trial's mount set is not entered).

A rephrase resolves `ILlmProvider` alone. The supported way to get all of it is `Orkeon.Hosting.RunnerHost.Build(...)`
on the request's `MountPlan`, calling `AddForgeServices` in its `configureServices`, as the `orkeon` tool's factory
(`CliForgeEngineHostFactory`) does. That factory also adds what a host should mirror: the tool's LLM provider modules,
the RAG services `orkeon run` registers (the ONNX reranker), the embedding fingerprint's default home on the session's
mount (`/forge/embedding-fingerprint.json`), and, before it builds the host, the guards that refuse a settings entry
on a reserved root (`/sandbox`) and a mount selection the settings cannot resolve. The factory stays in the tool.

## Conversation, events and the user channel

A `ForgeConversation` is everything the forge talks back through, all optional but the events:

- `Events` (`IForgeEventSink`): the forge publishes `Orkeon.Application.Runs.RunEvent` records whose kinds are
  the constants of `Orkeon.Constants.Protocol.ForgeEventKinds`. `JsonLinesForgeEventSink` writes them as the
  `orkeon forge --events jsonl` stream, **byte for byte**: a program (Studio, a web front) that reads that
  stream today reads the sink's output tomorrow, with the same protocol (see
  [the run event bus](../architecture/run-event-bus.md)).
- `User` (`IForgeUserChannel`): the questions the forge asks (the message, the blueprint, the folders it
  proposes, the decision between options). A design cycle needs one: without it, `ComposeAsync` is refused
  (exit code 1) before anything is written. Adopting a resumed session's crew (`Adopt`) asks nothing.
- `Notices` (`IForgeNotices`) and `Terminal` (a `TextWriter`): warnings and human-readable lines.

The tool keeps the terminal renderer and the stdin/stdout channels.

## Scheduling

Promoting a team can schedule it on the machine. `ForgeOperatingSystem` (`ForgeWorkshopOptions.OperatingSystem`;
`ForgeOperatingSystem.Current()` for the machine the process runs on) holds the platform, the systemd unit
directory, a clock and an `IForgeOsCommands`, the only seam through which the forge runs the scheduler: `schtasks`
on Windows, `systemctl --user` (a systemd user timer) on Linux, the user's `crontab` everywhere else, macOS
included. `ScheduleAsync(teamDirectory, ForgeScheduleAction.Install | Check | Remove, conversation)` goes through
it. A server host supplies its own `IForgeOsCommands`, or one that refuses: the forge never reaches the host's
scheduler behind its back.

## The use-case gallery

`Orkeon.Forge.UseCases` holds `UseCaseCatalog` (the examples of `examples/usecases.json`, embedded with their
crew files and data), `UseCase`, `UseCaseLanguages`, `UseCaseExporter` (copy a use case out to a folder) and
`UseCaseSearchEngine`. The search ranks by meaning with a local embedding model; the model is a seam, a
`Func<IEmbeddingProvider>` the host passes to the engine (`UseCaseLocalModel` is the tool's choice, the
on-device BGE-micro model of `Orkeon.Tools.Embeddings.Local`). A host without that model passes its own provider,
or none and keeps the keyword path.

`UseCaseExporter.Export` enforces the gallery's export rules itself, before a byte is written: it throws
`UseCaseExportRefusedException`, whose `Code` is `USECASES-NOT-IMPORTABLE` for a reference-only use case
(searchable and readable, never exported) and `USECASES-DESTINATION-NOT-EMPTY` for a destination that is a file
or a folder holding something (an export never merges). `UseCaseExporter.EnsureExportable(useCase)` runs the first
check alone, for a caller that has no destination yet. A write the disk refuses halfway takes back what the export
wrote.

## What stays in the tool

Argument parsing, the terminal renderer, the stdin/stdout user channels and `CliForgeEngineHostFactory`
(the engine host built from the settings file) are in `Orkeon.Scripting.Cli`, the `orkeon` tool. The library
has no console and no settings-file reading of its own.

## File access

Every file the library reads or writes (the sessions directory, the trial folders, the extraction of the assistant
pack, the team folders a promotion, a rename or a schedule touches, the gallery's export) goes through an
`IFileSystemService`. `ForgeWorkshopOptions.FileSystem` is how a host maps its own roots: the paths the workshop is
handed (`Workspace`, team folders, a promotion's destination, a read folder) are host paths, resolved through it, and
a path outside every mount it gives is refused (see [Refusals](#refusals-failures-and-cancellation)). The paths the
forge reports (the event stream, the session documents, the mount plans) stay the host's physical paths.

That file system is the host's own, not the one its agents get:

- **Not the agents' service.** The `IFileSystemService` a host registers for its agents (`internalAccess` false,
  agent scopes, the agent-facing `PathValidator`) is the wrong one to hand the forge: that validator refuses
  writing a script, and a promotion writes the team's launchers (`run.sh`, `run.cmd`).
- **What to build.** Mounts on the host's own roots, with the rights `Read | Write | Create | Delete`, and a path
  validator that allows script extensions.
- **Left null**, the workshop uses the machine's roots (`/` on Unix, each ready drive on Windows) with every right,
  and mounts a root it has not seen yet (a UNC share, a drive mapped later) the first time a path under it is used.

A directory move (a rename, a promotion) is one atomic rename on the disk, made after the service has checked the
rights (`Delete` on the source, `Create` on the destination): a failure leaves the folder whole where it was, and
both folders must sit on the same volume. `UseCaseExporter.Export` has an overload that takes the same file system as its
last argument. What the scheduler installs in the operating system's own folders (systemd user units) is outside
the file system: it belongs to the operating system.
