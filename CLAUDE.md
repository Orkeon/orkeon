# CLAUDE.md

Orkeon is a C# framework (.NET 10) for teams of AI agents that collaborate on tasks through LLMs: crews of agents, tasks and tools, run in six orchestration modes over 16 LLM providers with 135 built-in tool classes. The version lives in `src/Directory.Build.props` alone (`VersionPrefix` + `VersionSuffix`; the publish workflow refuses a `v*` tag that does not match it), so prose never states it; `git tag` is the authority on what is tagged, so prose never asserts tag state either.
Start from `docs/INDEX.md` (`docs/fr/` is its full French mirror). Known gaps between what ships and what is wired are in `docs/reference/limitations.md`, tracked in the maintainers' `GAP-00-PLAN.md` (backstage repository): check there before assuming a registered surface is invoked.
Decisions live in `docs/adr/`; breaking changes and migration tables in `CHANGELOG.md`.

## Commands

The test runner is Microsoft.Testing.Platform, not VSTest (`global.json` `"test": { "runner": "Microsoft.Testing.Platform" }`). A `--filter` that matches zero tests in a module is an error (exit 8), not an empty success: so a solution-wide run is never narrowed by excluding a project, and a solution-wide filter most modules do not match takes `-- --ignore-exit-code 8`. VSTest-only flags (`--collect`, `--logger`, `--blame`) are rejected.

```bash
dotnet build Orkeon.sln --no-restore            # CI builds -c Release -warnaserror: zero warnings
dotnet test Orkeon.sln --no-build --filter "Category!=Integration&Category!=Slow"   # what ci.yml runs
dotnet test tests/core/Orkeon.Domain.Tests/Orkeon.Domain.Tests.csproj --no-build --filter "FullyQualifiedName~MyTest"
dotnet test Orkeon.sln --no-build --filter "Category=Integration|Category=Slow" -- --ignore-exit-code 8   # Docker required
dotnet restore Orkeon.sln                       # only when a dependency changed
python3 scripts/third-party-notices.py          # after any package change; CI runs it with --check
dotnet pack Orkeon.sln --configuration Release --output ./artifacts
```

Tests needing Docker, a network service or minutes of runtime carry `[Trait("Category", "Integration")]` or `[Trait("Category", "Slow")]`; `integration.yml` runs them nightly.

Restore, build and caches:
- `dotnet build` takes `--no-restore` and `dotnet test` takes `--no-build` once a build succeeded: a restore or a rebuild costs minutes for nothing. Restore only when a `.csproj`, `Directory.Packages.props` or lock file changed.
- Under Linux every restore reads and fills `<repository>/packages` (`RestorePackagesPath` in `Directory.Build.props`; a worktree links its `packages` there), never `~/.nuget/packages`. Never override that path, per-project or otherwise: every package would be downloaded again. An offline restore passes `-p:NuGetAudit=false` (the audit refetches nuget.org's advisories when its cache expired); CI keeps the audit.
- Package and image caches (`packages/`, the NuGet caches, Docker images) are never deleted: they take gigabytes and an hour to rebuild.
- Git worktrees and temporary directories a task created are cleaned up at its end.

SonarQube: `SONAR_TOKEN=<your-token> bash scripts/sonar-analyze.sh` starts the server, scans with coverage and writes the report under `sonarqube/`. The 9.9 LTS server takes `sonar.login`, not `sonar.token`; coverage goes through `dotnet-coverage` (`--collect:"XPlat Code Coverage"` does not work under MTP); there is no `sonar-project.properties`, every parameter is passed on the command line.

## Rules

### Branching

`main` takes changes only through a pull request. Before the first change of a new piece of work, read `git branch --show-current`; on `main`, create a branch first: `feature/<slug>` (a new capability or behaviour), `fix/<slug>` (a bug, regression or CI repair) or `chore/<slug>` (no behaviour change: docs, refactoring, dependencies, tooling), the slug short, lowercase and hyphenated. On any other branch, continue on it.

### Before a pull request is opened or updated

`bash scripts/pre-pr-check.sh` runs before every `gh pr create` and before every push to a branch with an open pull request: it catches what the CI refuses and a local build accepts (the .NET 11 SDK's analyzers, the CodeQL rules that have fired, the gitleaks scan of the history), listed in `.github/pre-pr-checks.md`. A `FAIL` line is fixed before the push; a `note` line is read against that file's tables. A run with no `FAIL` records its pass, `quick` or `full`, for the commit it checked (`.git/pre-pr-check/<sha>`); a branch that changes C# or MSBuild files needs `--full` (the Release build without incremental, where a stale project hides a warning, and the fast tests). After the push, read `gh pr checks <n>` until every check has ended. When the CI refuses something the script let through, add the rule to the file, its pattern to the script and its case to `bash scripts/pre-pr-check.sh --self-test` in the same pull request.

### File I/O goes through the VFS

Framework code does its file I/O through an injected `IFileSystemService` and virtual paths (`/workspace/...`, `/output/...`, `/tmp/...`), never `System.IO.File`, `Directory`, `FileStream`, `FileInfo`, `DirectoryInfo` or `FileSystemWatcher`: the VFS checks mounts and `FileAccessRights` and redacts physical paths from errors. The `Orkeon.Compliance.Vfs` analyzer fails the build otherwise; its exceptions (the VFS itself, bootstrap code marked `// EXCEPTION-BOOTSTRAP`, system probing marked `// OUT-OF-SCOPE`, tests through `DiskBackedFileSystemService`) are in `docs/architecture/vfs-compliance.md`.

### Executable bit

Every `.sh` script, and every shebang script meant to be run directly (`.py`, `.mjs`), is tracked as mode `100755` (`file-modes.yml` checks it): a Linux or macOS clone of a `100644` script fails with `permission denied`, and an NTFS mount hides the problem. Set the bit in the index with `git update-index --chmod=+x <path>`; `git ls-files -s -- '*.sh'` shows it. The same holds in the `backstage` and `experiments` repositories.

### Test doubles and assertions

Native xUnit assertions only, and no mocking framework (Moq, NSubstitute, FakeItEasy) or fluent assertion library (FluentAssertions, Shouldly, Verify), by design. Doubles are hand-written classes named `Mock*`, `Fake*` or `Stub*` after the interface they implement, in the consuming test project's `Doubles/` (or `Fakes/`) folder, exposing plain fields to configure or inspect; the reference is `tests/core/Orkeon.Infrastructure.Tests/Doubles/MockTaskRepository.cs`. Tests must hold when several passes run at once (`LoopbackPorts`, no unit test bounding a duration): `CONTRIBUTING.md`, "Testing".

### DTO conventions (`Orkeon.Application`)

- `sealed record` with `{ get; init; }`, the `required` keyword (never `[Required]`), `ImmutableList<T>` / `ImmutableDictionary<K,V>` (never `List<T>` / `Dictionary<K,V>`).
- Suffixes: `*Dto` for read/transfer, `*Request` for the input of a port, `*Command` for a CQRS command, `*Response` for a port's answer record (`AgentChannelResponse`).
- `[JsonPropertyName("snake_case")]` on every API-exposed DTO.
- Business rules go in `ICommandValidator<T>`, never Data Annotations.
- One DTO per concept, no duplicate definitions; enums in dedicated `*Enums.cs` files in the entity's DTOs folder.

### Other rules

- **Console**: framework code never references `System.Console` (`ORKCON001` fails the build). Output goes to an injected `ILogger`, terminal I/O through `IRunnerConsole`, `IConsoleAdapter`, `ITerminalProbe` or a `TextWriter`/`TextReader` parameter: `docs/architecture/console-compliance.md`.
- **Namespace collision**: `Orkeon.Domain.Task` collides with `System.Threading.Tasks.Task`. In a file that imports both, write every `Task` as `System.Threading.Tasks.Task`.
- **Two scripting projects** (ADR-007): `Orkeon.Cli.Commands.Scripting` (`src/cli/`) is a library of TypeScript-scripted interactive commands; `Orkeon.Scripting.Cli` (`src/scripting/`) is the `orkeon` dotnet tool (`AssemblyName=orkeon`). The project whose last segment is `Cli` is the executable.
- **LLM options**: an option declared on a provider that cannot honour it produces a structured warning, never a silent drop (`docs/architecture/llm-providers.md`).
- **Tool names**: `IToolRegistry.RegisterToolAsync` refuses a name another tool already holds; new tools follow `docs/tools/new-tool-pattern.md`.
- **Doc claims**: `scripts/check-doc-claims.py` checks the counts stated here and in the READMEs against the code and refuses any Orkeon version in the documentation (CHANGELOG aside); `scripts/check-docs-parity.sh` checks the `docs/fr/` mirror. Run both after changing either. A changed docs page is mirrored in `docs/fr/` in the same commit.

## What the code does not show

- The repository holds **54 src projects** and **37 test projects** (`Orkeon.sln`; examples in `examples/Orkeon.Examples.sln`), all `net10.0`; `tests/` mirrors `src/`, shared fixtures are in `tests/shared/Orkeon.Tests.Shared`.
- `Orkeon.Domain` references only `Orkeon.Constants.Llm` (ADR-009). The allowed cross-layer exceptions are ADR-002, 003, 005, 006, 009, 012 and 013; a new cross-layer reference needs an ADR.
- `backstage/` and `experiments/` are not part of this repository: they are the maintainers' private repositories (`Orkeon/backstage`, `Orkeon/experiments`), cloned on their own into those folders and excluded locally (`.git/info/exclude`), never submodules. Their content never goes into this public repository. `backstage` holds project management: tasks are `backstage/tasks/<PREFIX>-<NN>-<slug>.md`, never a root `todo/`; it is committed and pushed in its own repository, with no pointer to bump here.
