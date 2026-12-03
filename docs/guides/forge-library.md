# The forge as a library

`Orkeon.Forge` is the forge (`orkeon forge`, see [Forge a team from a need](../getting-started/forge-a-team-from-a-need.md))
and the use-case gallery (`orkeon usecases`) as a NuGet package. A .NET host that is not the `orkeon` tool
(a service, an IDE backend, a desktop shell) runs the same forge in-process, on its **own** LLM providers,
secrets and logging, and gets typed results instead of an exit code and printed lines.

> **Experimental** (`ORKEXP011`, see [experimental APIs](../reference/experimental-apis.md)): the surface may
> change in a minor release. Behaviour of `orkeon forge` and `orkeon usecases` is unchanged by the move.

```bash
dotnet add package Orkeon.Forge     # depends on Orkeon, Orkeon.Scripting and Orkeon.Tools
```

## Running a cycle

```csharp
#pragma warning disable ORKEXP011
var workshop = new ForgeWorkshop(new ForgeWorkshopOptions
{
    Workspace = workspacePath,
    EngineHosts = new MyEngineHostFactory(),
});

ForgeOutcome outcome = await workshop.ComposeAsync(
    new ForgeComposeRequest { Need = "Summarise the weekly sales report", Auto = true },
    new ForgeConversation { Events = new JsonLinesForgeEventSink(output) });
```

`ForgeWorkshop` carries the forge's verbs: `ComposeAsync` (the cycle: brief, composition, trial, verdict),
`PromoteAsync`, `RenameAsync`, `ReopenAsync`, `ScheduleAsync`, `RephraseAsync` (the need restated by the
model), `ListSessions` and `ReadSession`. Each answers a typed value, never an exit code to parse:

- `ForgeOutcome`: `Succeeded`, `ExitCode` (the codes `orkeon forge` returns), `Stop` (why the cycle
  stopped), `Message`, and the `Session` it touched (`ForgeSessionSummary`).
- `ForgeSessionSnapshot` (from `ReadSession`): the session as it is on disk, with its
  `ForgeBudgetSnapshot` and its transcript (`ForgeTranscriptTurn`), so a host draws a session without
  parsing files.
- `ForgeRephraseOutcome` for `RephraseAsync`.

## The host-services seam

The forge needs an engine: LLM providers, secrets, RAG, logging. It does not build one, the host does,
through `IForgeEngineHostFactory`:

- `Create(ForgeEngineHostRequest)` returns an `IForgeEngineHost`: its `Services` (an `IServiceProvider`),
  `HasLanguageModel`, and the `MountWarnings` the host noticed. The request names the `Purpose` (a cycle or
  a rephrase), the `MountPlan` the forge computed and an `AddForgeServices` callback the host applies to its
  service collection.
- `IsScriptToolchainAvailable()` and `LauncherSettingsPath` say whether the scripts can be bundled and
  where the launcher settings live.
- A host that cannot serve a request throws `ForgeEngineHostRefusedException`; the forge turns it into a
  refused `ForgeOutcome` (exit code 1).

The `orkeon` tool's factory (`CliForgeEngineHostFactory`) builds the host from the settings file as it
always did; it stays in the tool.

## Conversation, events and the user channel

A `ForgeConversation` is everything the forge talks back through, all optional but the events:

- `Events` (`IForgeEventSink`): the forge publishes `Orkeon.Application.Runs.RunEvent` records whose kinds are
  the constants of `Orkeon.Constants.Protocol.ForgeEventKinds`. `JsonLinesForgeEventSink` writes them as the
  `orkeon forge --events jsonl` stream, **byte for byte**: a program (Studio, a web front) that reads that
  stream today reads the sink's output tomorrow, with the same protocol (see
  [the run event bus](../architecture/run-event-bus.md)).
- `User` (`IForgeUserChannel`): the questions the forge asks (the message, the blueprint, the folders it
  proposes, the decision between options). A design cycle needs one: without it, `ComposeAsync` ends with a
  failed `ForgeOutcome`. Adopting a resumed session's crew (`Adopt`) asks nothing.
- `Notices` (`IForgeNotices`) and `Terminal` (a `TextWriter`): warnings and human-readable lines.

The tool keeps the terminal renderer and the stdin/stdout channels.

## Scheduling

Promoting a team can schedule it on the machine. `ForgeOperatingSystem` (`ForgeWorkshopOptions.OperatingSystem`;
`ForgeOperatingSystem.Current()` for the machine the process runs on) holds the platform, the systemd unit
directory, a clock and an `IForgeOsCommands`, the only seam through which the forge runs `systemctl`,
`launchctl` or `schtasks`. `ScheduleAsync(teamDirectory, ForgeScheduleAction.Install | Check | Remove, ...)`
goes through it. A server host supplies its own `IForgeOsCommands`, or one that refuses: the forge never
reaches the host's scheduler behind its back.

## The use-case gallery

`Orkeon.Forge.UseCases` holds `UseCaseCatalog` (the examples of `examples/usecases.json`, embedded with their
crew files and data), `UseCase`, `UseCaseLanguages`, `UseCaseExporter` (copy a use case out to a folder) and
`UseCaseSearchEngine`. The search ranks by meaning with a local embedding model; the model is a seam, a
`Func<IEmbeddingProvider>` the host passes to the engine (`UseCaseLocalModel` is the tool's choice, the
on-device BGE-micro model of `Orkeon.Tools.Embeddings.Local`). A host without that model passes its own provider,
or none and keeps the keyword path.

## What stays in the tool

Argument parsing, the terminal renderer, the stdin/stdout user channels and `CliForgeEngineHostFactory`
(the engine host built from the settings file) are in `Orkeon.Scripting.Cli`, the `orkeon` tool. The library
has no console and no settings-file reading of its own.

## File access

Every file the library reads or writes (the sessions directory, the trial folders, the extraction of the assistant
pack, the team folders a promotion, a rename or a schedule touches, the gallery's export) goes through an
`IFileSystemService`. `ForgeWorkshopOptions.FileSystem` is how a host maps its own roots: the paths the workshop is
handed (`Workspace`, team folders, a promotion's destination, a read folder) are host paths, resolved through it, and
a path outside every mount it gives is refused (`ListSessions` throws `FileAccessDeniedException`; a verb returns a
refused `ForgeOutcome`). Left null, the workshop uses the machine's roots with every right. The paths the forge
reports (the event stream, the session documents, the mount plans) stay the host's physical paths.
`UseCaseExporter.Export` takes the same file system as an optional last argument. What the scheduler installs in the
operating system's own folders (systemd user units) is outside the file system: it belongs to the operating system.
