# Orkeon.Tools

Part of [Orkeon](https://github.com/Orkeon/orkeon) — build and orchestrate AI agent teams in .NET, described in declarative YAML, programmatic TypeScript (`.ork.ts`) or pure C#.

**Orkeon.Tools** bundles the built-in agent tool families in one package: file system, web and HTTP (scraping, APIs, search, and a browser: Firefox, Chrome, Edge, Brave or Safari over WebDriver BiDi), structured data (CSV, PDF, XLSX, XML, JSON, and database queries across SQLite, SQL Server, PostgreSQL, MySQL, MongoDB, ArcadeDB over Bolt and JanusGraph over Gremlin), secure code execution, e-mail (IMAP, POP3 and SMTP through MailKit, Outlook.com and Microsoft 365 through Microsoft Graph, `.eml` parsing), cloud drives (Google Drive through the Drive API, OneDrive through Microsoft Graph, both over plain HTTP), chat (Microsoft Teams through Microsoft Graph, over plain HTTP), EventHub messaging, RAG search and ingestion, and the RaggableTree codebase-analysis tools. It is published separately from [Orkeon](https://www.nuget.org/packages/Orkeon) so that consumers who never use these tools do not inherit their third-party dependencies (database drivers, PDF and spreadsheet libraries, MailKit and MimeKit).

## Install

```
dotnet add package Orkeon.Tools
```

The package depends on `Orkeon`, which is restored automatically.

## Documentation

- [Tools inventory](https://github.com/Orkeon/orkeon/blob/main/docs/tools/inventory.md)
- [Overview](https://github.com/Orkeon/orkeon/blob/main/docs/getting-started/overview.md)
- [Repository & getting started](https://github.com/Orkeon/orkeon)

MIT © Orkeon Contributors
