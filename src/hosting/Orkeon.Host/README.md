# Orkeon.Host

Part of [Orkeon](https://github.com/Orkeon/orkeon) — build and orchestrate AI agent teams in .NET, described in declarative YAML, programmatic TypeScript (`.ork.ts`) or pure C#.

**Orkeon.Host** is the service host daemon: a long-running process that holds a crew
registry, exposes a chat gateway, drives channels (Discord, `Orkeon:Host:Discord`,
Microsoft Teams, `Orkeon:Host:Teams`, and Telegram, `Orkeon:Host:Telegram`; `Orkeon:Host:Files` gives each conversation its
`/inbox` and `/outbox` folders) and, when `Orkeon:Host:A2A` turns it on, serves the crews
it exposes to other agents over A2A. Its
assembly — and the launcher in the archives — is named `orkeon-host`.

## Distribution

`IsPackable=false`, and **not a dotnet tool**: `dotnet tool install orkeon-host` resolves
nothing. It is an installer binary, shipped self-contained in the multi-app release
archives (with the `deploy/` tree: systemd unit, SCM registration script, Dockerfile.host)
and as the per-machine Windows service MSI `orkeon-host-<version>-win-x64.msi`, which
registers the `Orkeon` service under `NT SERVICE\Orkeon`. See the
[publication matrix](https://github.com/Orkeon/orkeon/blob/main/docs/reference/publication-matrix.md).

## Documentation

- [Service host — channels, files, A2A](https://github.com/Orkeon/orkeon/blob/main/docs/architecture/service-host.md)
- [Hosting reference](https://github.com/Orkeon/orkeon/blob/main/docs/reference/hosting.md)
- [Repository & getting started](https://github.com/Orkeon/orkeon)

MIT © Orkeon Contributors
