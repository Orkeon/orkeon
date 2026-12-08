# Orkeon.Forge

The Orkeon forge and the use-case gallery as a library. The forge turns a need into a team of agents: a
brief, a composition, a trial on a test bench, a verdict against your own criteria, then a promotion
(`orkeon forge` is its command line). The gallery is the catalogue of example use cases (`orkeon usecases`),
searchable by meaning. This package lets a .NET host run both in-process, on its own services, without
starting the `orkeon` tool.

> **Experimental.** The public surface is marked `[Experimental("ORKEXP011")]`: it may change in a minor
> release, and your code gets the `ORKEXP011` diagnostic where it names one of these types. Suppress it
> deliberately (`<NoWarn>$(NoWarn);ORKEXP011</NoWarn>`) once you accept that.

## What you get

- `ForgeWorkshop`: the forge's verbs (`ComposeAsync`, `PromoteAsync`, `RenameAsync`, `ReopenAsync`,
  `ScheduleAsync`, `RephraseAsync`, `ListSessions`, `ReadSession`), each answering a typed outcome
  (`ForgeOutcome`, `ForgeSessionSummary`, `ForgeSessionSnapshot`, `ForgeRephraseOutcome`) instead of an exit code
  printed. The async verbs take an optional `CancellationToken` and throw nothing they can describe: a refusal is
  exit 1 and a failure 2, each with its code (`Orkeon.Constants.Protocol.ForgeErrorCodes`); a cancellation is 130.
- `IForgeEngineHostFactory` / `IForgeEngineHost`: the seam through which the host supplies the engine's
  services (LLM providers, secrets, RAG, logging).
- `ForgeConversation`: where the forge talks back: an `IForgeEventSink` (events are
  `Orkeon.Application.Runs.RunEvent` records; `JsonLinesForgeEventSink` is the sink `orkeon forge --events jsonl`
  writes its stream with), an `IForgeUserChannel` for the person's side, `IForgeNotices`, a terminal writer.
- `ForgeOperatingSystem` / `IForgeOsCommands`: the scheduling of a promoted team on the machine (`schtasks` on
  Windows, a systemd user timer on Linux, the user's `crontab` elsewhere, macOS included). A server host supplies
  its own commands, or refuses.
- `Orkeon.Forge.UseCases`: `UseCaseCatalog` (immutable, in the manifest's order; `ForgeWorkshopOptions.UseCases`
  hands the workshop a catalogue of your own), `UseCaseSearchEngine` (its model is a required
  `Func<IEmbeddingProvider>` the host supplies, and the engine owns and disposes what it returns), `UseCaseExporter`
  (it refuses an unknown id, a reference-only use case and a destination that holds something, with a
  `UseCaseExportRefusedException`, and takes back a failed export) and friends.
- The event vocabulary is `Orkeon.Constants.Protocol.ForgeEventKinds` and the codes
  `Orkeon.Constants.Protocol.ForgeErrorCodes`: stable, not experimental.

## A host running the forge

```csharp
#pragma warning disable ORKEXP011
using Orkeon.Forge;

var workshop = new ForgeWorkshop(new ForgeWorkshopOptions
{
    Workspace = "/srv/orkeon/workspace",
    EngineHosts = new MyEngineHostFactory(),   // your IForgeEngineHostFactory
});

var outcome = await workshop.ComposeAsync(
    new ForgeComposeRequest { Need = "Triage the support inbox every morning", Auto = true },
    new ForgeConversation
    {
        Events = new JsonLinesForgeEventSink(Console.Out),
        User = new MyUserChannel(),   // your IForgeUserChannel: a design cycle needs one
    },
    cancellationToken);

Console.WriteLine(outcome.Succeeded ? outcome.Session?.Slug : outcome.Message);
```

`MyEngineHostFactory` builds an `IForgeEngineHost` for each `ForgeEngineHostRequest` (a cycle, or a
rephrase of the need): the `IServiceProvider` of a host that has your LLM provider registered. A cycle
resolves the engine's services from it (logging, configuration, the agents' `IFileSystemService`, the crew
factory, orchestration and definition loader, the path validator, the decision model when the circuit is on)
and the forge's own, which the request's `AddForgeServices` registers. The supported way to get them all is
`Orkeon.Hosting.RunnerHost.Build(...)` on the request's `MountPlan` with `AddForgeServices` applied, as the
`orkeon` tool's own factory, `CliForgeEngineHostFactory`, does from the settings file; mirror what it adds too
(the provider modules, the RAG services, the embedding fingerprint, the reserved-root and mount-selection
guards). The guide lists every service.
`MyUserChannel` carries the person's whole side: the interview's messages, the decisions, an amended blueprint,
the confirmed folders and the fill step; without a channel a design cycle is refused (`FORGE-REQUEST-INVALID`,
exit code 1) before anything is written. `MyEngineHostFactory`'s hosts must tolerate a second `Dispose`.

## What stays in the tool

Argument parsing, the terminal renderer, the stdin/stdout user channels and the factory that reads the
settings file stay in the `orkeon` dotnet tool (`Orkeon.Scripting.Cli`): `orkeon forge` and `orkeon usecases` are
this library behind a command line. What changed in their behaviour since the move is in the CHANGELOG.

## File access

Every file the library reads or writes goes through an `IFileSystemService`: set
`ForgeWorkshopOptions.FileSystem` to map the host's own roots. The paths the workshop is handed are host paths
resolved through it, and a path outside its mounts is refused: a verb ends with exit 1 (on the event stream for a
cycle without a `Terminal`, `FORGE-PATH-OUTSIDE` for a workspace or a read folder, `FORGE-TEAM-UNREADABLE` for a
team folder, `FORGE-PROMOTE-FAILED` for a promotion's destination; with a `Terminal`, a notice and no event for
the first), `ListSessions` and `ReadSession` throw `FileAccessDeniedException`. The paths the forge reports (events, session documents) stay the host's physical
paths.

Build that service for the forge, not the one your agents get: the agent-facing `PathValidator` refuses writing
a script, and a promotion writes the team's launchers (`run.sh`, `run.cmd`). Mount the host's own roots with
`Read | Write | Create | Delete` and use a validator that allows script extensions. It must be disk-backed: a
directory move (rename, promotion), a move that refuses an existing destination and the launchers' executable bit
are made on the physical paths it resolved and checked. The forge waits on its tasks synchronously, so it must not
resume on a captured synchronization context (or run the forge off a UI thread). Left null, the workshop uses its
own file system over the machine's roots with every right (`/` on Unix; on Windows each root mounted at its first
use, no drive probed), whose mounts form one trust domain: a link from one root into another is followed.

Depends on `Orkeon`, `Orkeon.Scripting` and `Orkeon.Tools`. Guide: `docs/guides/forge-library.md`.
