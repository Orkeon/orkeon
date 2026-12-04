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
  (`ForgeOutcome`, `ForgeSessionSummary`, `ForgeSessionSnapshot`) instead of an exit code printed. The async
  verbs take an optional `CancellationToken`; a refusal is exit 1, a failure 2, a cancellation 130.
- `IForgeEngineHostFactory` / `IForgeEngineHost`: the seam through which the host supplies the engine's
  services (LLM providers, secrets, RAG, logging).
- `ForgeConversation`: where the forge talks back: an `IForgeEventSink` (events are
  `Orkeon.Application.Runs.RunEvent` records; `JsonLinesForgeEventSink` writes the `orkeon forge --events jsonl`
  stream byte for byte), an `IForgeUserChannel` for the questions it asks, `IForgeNotices`, a terminal writer.
- `ForgeOperatingSystem` / `IForgeOsCommands`: the scheduling of a promoted team on the machine (`schtasks` on
  Windows, a systemd user timer on Linux, the user's `crontab` elsewhere, macOS included). A server host supplies
  its own commands, or refuses.
- `Orkeon.Forge.UseCases`: `UseCaseCatalog`, `UseCaseSearchEngine` (its model is a `Func<IEmbeddingProvider>`
  the host supplies), `UseCaseExporter` (it refuses a reference-only use case and a destination that holds something, with a
  `UseCaseExportRefusedException`) and friends.
- The event vocabulary is `Orkeon.Constants.Protocol.ForgeEventKinds`: stable, not experimental.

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
`MyUserChannel` answers the questions the forge asks the person (the brief, the blueprint, the folders);
without a channel a design cycle is refused (exit code 1) before anything is written.

## What stays in the tool

Argument parsing, the terminal renderer, the stdin/stdout user channels and the factory that reads the
settings file stay in the `orkeon` dotnet tool (`Orkeon.Scripting.Cli`). The behaviour of `orkeon forge`
and `orkeon usecases` is unchanged.

## File access

Every file the library reads or writes goes through an `IFileSystemService`: set
`ForgeWorkshopOptions.FileSystem` to map the host's own roots. The paths the workshop is handed are host paths
resolved through it, and a path outside its mounts is refused: a verb ends with exit 1 (`FORGE-PATH-OUTSIDE` for
a cycle), `ListSessions` and `ReadSession` throw `FileAccessDeniedException`. The paths the forge reports
(events, session documents) stay the host's physical paths.

Build that service for the forge, not the one your agents get: the agent-facing `PathValidator` refuses writing
a script, and a promotion writes the team's launchers (`run.sh`, `run.cmd`). Mount the host's own roots with
`Read | Write | Create | Delete` and use a validator that allows script extensions. Left null, the workshop uses
the machine's roots with every right, and mounts a root it has not seen yet (a UNC share, a drive mapped later)
at its first use. A directory move (rename, promotion) is one atomic rename on the disk, made after the service
has checked the rights.

Depends on `Orkeon`, `Orkeon.Scripting` and `Orkeon.Tools`. Guide: `docs/guides/forge-library.md`.
