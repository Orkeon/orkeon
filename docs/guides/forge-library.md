> 🇫🇷 [Version française](../fr/guides/forge-library.md)

# The forge as a library

`Orkeon.Forge` is the forge (`orkeon forge`, see [Forge a team from a need](../getting-started/forge-a-team-from-a-need.md))
and the use-case gallery (`orkeon usecases`) as a NuGet package. A .NET host that is not the `orkeon` tool
(a service, an IDE backend, a desktop shell) runs the same forge in-process, on its **own** LLM providers,
secrets and logging, and gets typed results instead of an exit code and printed lines.

> **Experimental** (`ORKEXP011`, see [experimental APIs](../reference/experimental-apis.md)): the surface may
> change in a minor release. `orkeon forge` and `orkeon usecases` are this library behind a command line; what
> changed in their behaviour since the move is listed in the CHANGELOG. The event vocabulary the forge publishes
> (`Orkeon.Constants.Protocol.ForgeEventKinds`) and its codes (`Orkeon.Constants.Protocol.ForgeErrorCodes`) are not
> experimental: see [the stability policy](../reference/stability.md).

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
  (`ForgeSessionSummary`). A new session the verb refused and deleted is named by no outcome.
- `ForgeSessionSnapshot` (from `ReadSession`): the session as it is on disk, with its `ForgeBudgetSnapshot` and its
  transcript (`ForgeTranscriptTurn`), so a host draws a session without parsing files. `ReadSession` answers null
  when no session has that slug, and when the slug is not one (below).
- `ForgeRephraseOutcome` for `RephraseAsync(need, events, cancellationToken)`: `ExitCode`, `Text`, `ErrorCode` and
  `Message` (below).

### Refusals, failures and cancellation

The verbs do not throw for what they can describe; they end with an outcome. Only an argument the signature
forbids (a null request or conversation, a blank team folder or name) throws `ArgumentException`.

- A refusal is `ExitRefused` (1), a failure nobody foresaw `ExitFailed` (2). A cancelled token, or a user channel
  that closes mid-question, is `ExitCancelled` (130); a cycle's session is saved and resumable.
- Every code is a constant of `Orkeon.Constants.Protocol.ForgeErrorCodes`, save the refusal of an unknown use case,
  which carries the gallery's own `USECASES-UNKNOWN-ID` (`UseCaseErrorCodes.UnknownId`).
- What a refusal produces depends on the conversation: **on a stream** (a `ForgeConversation` without `Terminal`, a
  host reading the events) or **on a terminal** (`Terminal` set, a person reading the rendered events). The `error`
  carries its code and `terminal: true`; `session.finished` closes on the status the session keeps, or `failed` when
  no session is left (never opened, or deleted with the refusal). The `orkeon` tool writes every notice on stderr.

| Refusal | On a stream | On a terminal |
|---|---|---|
| A refusal of `ComposeAsync`, `PromoteAsync` or `ReopenAsync` found before its work starts: a request it cannot act on, a path outside the mounts (the workspace, the read folder, an access denied on the way), an unknown reference, an unknown or corrupt session, a session in a state the verb refuses (a failed resume, an `Edit` not at its pause, a promotion of a session not Ready), no script toolchain, no language model, the settings the engine host refuses, a reopen that cannot point its session at a moved folder | `error`, `session.finished` | one notice, no event |
| The settings refused by a host that said why itself (`Reported`) | `error`, `session.finished` | nothing from the forge |
| `FORGE-DECISION-UNAVAILABLE` (a `required` crew, the decision circuit off, not `Dry`) | `session.started`, `error`, `session.finished`, and the notice | `session.started`, `session.finished` rendered, and the notice |
| An `Edit` out of iterations (`FORGE-BUDGET-EXHAUSTED`) | `session.started`, `error`, `session.finished`, and the notice | the same events rendered, and the notice |
| An adoption not at its pause (`FORGE-INVALID-STATE`) | `session.started`, `error`, `session.finished` | the same events rendered, and the notice |
| An edited blueprint refused once read | `session.started`, its `error`s, `session.finished` on `paused` | the same events rendered |
| A reopen whose team folder is outside the mounts, absent or unreadable (`FORGE-TEAM-UNREADABLE`) | `error`, `session.finished` | the same events rendered, and the notice |
| A promotion whose destination is outside the mounts or whose write failed (`FORGE-PROMOTE-FAILED`) | `session.started`, `error`, `session.finished` on `ready` | the same events rendered |
| A refusal of `ScheduleAsync` or `RenameAsync` | `error` | the `error` rendered |
| An access the mounts deny in the middle of `ScheduleAsync` or `RenameAsync` (`FORGE-PATH-OUTSIDE`) | `error`, and the notice | one notice, no event |

- A failure (exit 2) the workshop did not foresee is said through `Notices` whatever the conversation and, on a
  stream, is also an `error` `FORGE-ENGINE-CRASHED`, followed by `session.finished` for the verbs whose stream ends
  with it. A stage that fails inside a cycle is the engine's own: an `error` under the engine's code
  (`FORGE-STAGE-FAILED`…), then `session.finished` on `failed`, and no notice; the sentence is the outcome's
  `Message`. A cancellation is a notice; a cycle that already announced its session closes the stream on the status
  the session keeps.

| Verb | Refusal | Code |
|---|---|---|
| `ComposeAsync` | an unknown `Format` or `CrewDecision`; no `ForgeConversation.User` (unless `Adopt`); a `ReadDirectory` that is not a directory; a resume that would change the session's format or decision mode; an adoption that would change its decision mode; `Adopt` without `ResumeSlug` | `FORGE-REQUEST-INVALID` |
| `ComposeAsync` | a `Workspace` or a `ReadDirectory` outside the forge's file system, checked before any session is opened; an access its mounts deny on the way | `FORGE-PATH-OUTSIDE` |
| `ComposeAsync` | a `Reference` the workshop's catalogue does not hold, before any session is opened | `USECASES-UNKNOWN-ID` |
| `ComposeAsync`, `PromoteAsync` | a slug that is not one, or names no session | `FORGE-SESSION-UNKNOWN` |
| `ComposeAsync`, `PromoteAsync` | a session file missing or unreadable | `FORGE-SESSION-CORRUPT` |
| `ComposeAsync`, `PromoteAsync` | a resume of a failed session, an adoption not at the `Dry` pause, an `Edit` of a session not paused before its trial, a promotion of a session that is not Ready | `FORGE-INVALID-STATE` |
| `ComposeAsync` | a resumed script session and no script toolchain | `FORGE-ESBUILD-MISSING` |
| `ComposeAsync` | the engine host refuses its settings (`ForgeEngineHostRefusedException`, or a `RunnerSettingsException` later in the cycle) | `FORGE-SETTINGS-REFUSED` |
| `ComposeAsync` | the engine host has no language model | `FORGE-LLM-UNAVAILABLE` |
| `ComposeAsync` | a `required` crew and the host's decision circuit off; a `Dry` run only warns, since it stops before the trial | `FORGE-DECISION-UNAVAILABLE` |
| `PromoteAsync` | a `Workspace` outside the forge's file system | `FORGE-PATH-OUTSIDE` |
| `PromoteAsync` | a `Destination` outside the forge's file system, or a write that failed: the session stays Ready | `FORGE-PROMOTE-FAILED` |
| `ReopenAsync` | a `Workspace` outside the forge's file system | `FORGE-PATH-OUTSIDE` |
| `ReopenAsync` | a team folder outside the forge's file system, absent, or holding no crew it can read back | `FORGE-TEAM-UNREADABLE` |
| `ScheduleAsync` | a team folder outside the forge's file system, absent, or holding no launcher | `FORGE-TEAM-UNREADABLE` |
| `ScheduleAsync` | the scheduler's own refusals | `FORGE-SCHEDULE-NONE`, `FORGE-SCHEDULE-NAME-TAKEN`, `FORGE-SCHEDULE-REFUSED` |
| `RenameAsync` | a `Workspace` outside the forge's file system | `FORGE-PATH-OUTSIDE` |
| `RenameAsync` | a team folder outside the forge's file system, absent, or holding no team | `FORGE-TEAM-UNREADABLE` |
| `RenameAsync` | the rename's own refusals, and the scheduler's own code when putting a schedule back failed | `FORGE-RENAME-TAKEN`, `FORGE-RENAME-FAILED`, `FORGE-SCHEDULE-STILL-INSTALLED`, `FORGE-SCHEDULE-REFUSED`… |

All of these are exit 1. A cycle that runs adds the engine's own codes, each with its own exit code
(`FORGE-BRIEF-INCOMPLETE`, `FORGE-BLUEPRINT-INVALID`; `FORGE-BUDGET-EXHAUSTED`, which is exit 0 with
`session.finished` on `abandoned`…): [the command's list](../reference/cli.md#orkeon-forge) is the
complete one.

**Slugs.** A session slug is a folder name under `SessionsDirectory`. A slug that is blank, `.` or `..`, ends with a
dot or a space, holds `/`, `\`, `:` or a character a file name cannot hold, or is rooted names no session: it is
never turned into a path. The folder it names must also be a direct child of the sessions folder.

**A new session refused.** A new session refused once opened (the settings the host refuses, no language model, a
`required` crew without a decision circuit, an access the mounts deny before `session.started`) is deleted, and the
stream closes on `failed`; a resumed session keeps its status and resumes once the cause is fixed.

**Rephrase.** `RephraseAsync` never throws. Exit 0: `Text` holds the answer, `ErrorCode` and `Message` are null.
Exit 1: `FORGE-REQUEST-INVALID` (a blank need), `FORGE-SETTINGS-REFUSED`, `FORGE-LLM-UNAVAILABLE` or
`FORGE-REPHRASE-EMPTY`. Exit 2: `FORGE-REPHRASE-FAILED` (the model call or the engine host failed). On 1 and 2 `Text`
is null and `ErrorCode` and `Message` are set. Exit 130: `Text` and `ErrorCode` null, `Message` set. With an
`events` sink, a refusal or a failure is one `error` event and the answer one `need.rephrased` event; a rephrase has
no session, so no `session.finished`.

**Event numbering.** Each verb call writes its events through one writer: `seq` starts at 1 on every call and runs on
to its end, whatever ends it. A host that keeps one sink across calls sees `seq` start again at each call.

`ListSessions` and `ReadSession` are not verbs: a workspace outside the forge's file system makes them throw
`FileAccessDeniedException`.

## The host-services seam

The forge needs an engine: LLM providers, secrets, RAG, logging. It does not build one, the host does,
through `IForgeEngineHostFactory`:

- `Create(ForgeEngineHostRequest)` returns an `IForgeEngineHost`: its `Services` (an `IServiceProvider`),
  `HasLanguageModel`, and the `MountWarnings` the host noticed. The request names the `Purpose` (`Cycle` or
  `Rephrase`), the `MountPlan` the forge computed (`/workspace`, `/forge`, `/output` and the confirmed folders;
  empty for a rephrase) and an `AddForgeServices` callback the host applies to its service collection once, while
  it builds its container.
- `IForgeEngineHost.Dispose` must be idempotent: the forge may release a host before it deletes a session refused on
  it, then again as it leaves the operation.
- The factory's own `IsScriptToolchainAvailable()` and `LauncherSettingsPath` (members of
  `IForgeEngineHostFactory`, not of a host) say whether the scripts can be bundled and where the launcher settings
  live.
- A host that cannot serve a request throws `ForgeEngineHostRefusedException`; the forge turns it into a
  refused `ForgeOutcome` (exit code 1, `FORGE-SETTINGS-REFUSED`). In a cycle, the `MountWarnings` it carries go out
  first as `FORGE-MOUNT-AMBIGUOUS` warnings, on the same writer as the refusal. With `Reported` set, the host has
  already told the person: a terminal gets no notice, a stream gets the `error` and the closing
  `session.finished`; its `MountWarnings` are emitted all the same, before them.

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
  the constants of `Orkeon.Constants.Protocol.ForgeEventKinds`. `JsonLinesForgeEventSink` writes them one JSON
  document per line: it is the sink `orkeon forge --events jsonl` writes its stream with, so a program (Studio, a web
  front) that reads that stream reads the sink's output, with the same protocol (see
  [the run event bus](../architecture/run-event-bus.md)). `ForgeEventKinds.Inbound` lists the kinds a client writes
  back: `user.message`, `decision.made`, `blueprint.edited`, `folders.confirmed` and `folders.filled`. `folders.filled`
  goes both ways: the client writes it once the held folders are filled, the forge then emits it with what it found
  (`{ "folders": [{ "path", "entries" }] }`).
- `User` (`IForgeUserChannel`): the person's whole side of a design cycle: the interview's messages, the decisions
  between options, an amended blueprint, the confirmed folders and the fill step (`ReadUserMessageAsync`,
  `ReadDecisionAsync`, `ReadBlueprintAsync`, `ReadFoldersAsync`, `ReadFolderFillAsync`). A design cycle needs one:
  without it, `ComposeAsync` is refused (`FORGE-REQUEST-INVALID`, exit code 1) before anything is written. Adopting a
  resumed session's crew (`Adopt`) asks nothing.
- `Notices` (`IForgeNotices`): the sentences said outside the stream (a refusal on a terminal, a failure, a fallback).
  `Terminal` (a `TextWriter`): set when a person reads the rendered stream; it changes how refusals are said (above).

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
crew files and data, as `UseCaseCatalog.Embedded`; `UseCaseCatalog.Load` reads another), `UseCase`,
`UseCaseLanguages`, `UseCaseExporter` (copy a use case out to a folder) and `UseCaseSearchEngine`.

- **The catalogue** is immutable: `UseCases` and `Languages`, and the collections of each `UseCase`, keep the
  manifest's order and cannot be changed. A manifest that names an id twice or holds a blank id is refused.
  `Get(id)` throws `ArgumentException` on an empty id and `KeyNotFoundException` on an unknown one;
  `TryGet` answers false.
- **The workshop's catalogue.** `ForgeWorkshopOptions.UseCases` is the catalogue a composition's `Reference` is an id
  of, and the one a resumed session finds its recorded reference in; null means the built-in one. A host with its
  own catalogue hands the same one to every workshop over a workspace. The `orkeon` tool always uses the built-in
  one.
- **The search** ranks by meaning with a local embedding model; the model is a seam, a
  `Func<IEmbeddingProvider> loadModel` the host passes to `UseCaseSearchEngine(catalog, policy, loadModel)`
  (`UseCaseLocalModel` is the tool's choice, the on-device BGE-micro model of `Orkeon.Tools.Embeddings.Local`).
  `loadModel` is required, even for a policy that never searches by meaning: a host that wants no model passes a
  loader that throws, and the search runs by terms, saying so in `UseCaseAnswer.Degraded`. The engine owns what the
  loader returns: it disposes an `IDisposable` provider in `Dispose`, or as soon as it fails to embed the sheets. A
  host that hands in a shared instance (a singleton of its container) wraps it in a provider whose disposal does
  nothing. A cancelled search throws `OperationCanceledException`; `Dispose` during a search releases the model once
  that search ends, and only a search started after `Dispose` throws `ObjectDisposedException`.

`UseCaseExporter.Export(catalog, useCase, destination, language)`, and the overload that takes an
`IFileSystemService` last, enforce the gallery's export rules before a byte is written. They read only the use
case's id, and copy the catalogue's own sheet of that id:

- `UseCaseExportRefusedException`, whose `Code` is `USECASES-UNKNOWN-ID` for an id the catalogue does not hold,
  `USECASES-NOT-IMPORTABLE` for a reference-only use case (searchable and readable, never exported) and
  `USECASES-DESTINATION-NOT-EMPTY` for a destination that is a file or a folder holding something (an export never
  merges);
- `ArgumentException` for a relative destination;
- with the `IFileSystemService` overload, `FileAccessDeniedException` for a destination outside the file system's
  mounts, nothing written. The overload without a file system writes on the machine's own disk, wherever the
  destination lies: it has no mounts to refuse.

`UseCaseExporter.EnsureExportable(useCase)` runs the reference-only check alone, for a caller that has no
destination yet. An export that fails halfway, whatever the error, takes back what it wrote (the destination it
created, or what it wrote in an empty one) and throws its own error. With a host file system, that promise holds as
far as the file system lets it: it must grant Read on the destination (and list every entry), Write and Create to
export, and Delete to take a failed export back.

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
- **Disk-backed.** The service has no folder rename, no move that refuses an existing destination and no file mode:
  the workshop makes those three (a rename, a promotion, the launchers' executable bit) on the physical paths the
  service resolved and checked for the rights they need. An in-memory or remote file system, or a view that maps
  elsewhere, would not see them.
- **No captured context.** The forge waits on the service's tasks synchronously. A service that resumes on a captured
  synchronization context deadlocks when a forge operation is awaited from that context's thread (a WPF or WinForms
  UI thread): a host's service awaits with `ConfigureAwait(false)`, or the host runs the operation off that thread
  (`Task.Run`).
- **Links between mounts.** A host-supplied file system keeps its registry's rule: a link or a junction from one of
  its mounts into another is refused unless the registry sets `FileSystemRegistry.MountsShareOneTrustDomain` (see
  [VFS compliance](../architecture/vfs-compliance.md#mounts-rights-and-visibility)).
- **Left null**, the workshop uses its own file system over the machine: on Unix `/` with every right; on Windows no
  drive is probed up front, and each root (a drive, a UNC share) is mounted with every right the first time a path
  under it is used, as is a root mounted later on Unix. Its mounts form one trust domain: a link or a junction from
  one root into another is followed, and both mounts' rights apply. A malformed path (blank, holding a NUL, too long)
  or a link loop on the way is answered as absent; a dangling link counts as present, as `File.Exists` answers on
  Unix.

A directory move (a rename, a promotion) is one atomic rename on the disk, made after the service has checked the
rights (`Delete` on the source, `Create` on the destination): a failure leaves the folder whole where it was, and
both folders must sit on the same volume. A file move without overwrite refuses a destination created meanwhile.
What the scheduler installs in the operating system's own folders (systemd user units) is outside the file system:
it belongs to the operating system.
