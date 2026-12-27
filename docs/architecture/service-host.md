> 🇫🇷 [Version française](../fr/architecture/service-host.md)

# The service host and the chat gateway

**Scope**: `orkeon-host` — the daemon that hosts crews, the gateway that lets people reach them from a chat channel, and the A2A server that lets other agents run them.
**Audience**: whoever installs and operates Orkeon on a server.

Run from a terminal or embedded in a program, Orkeon assumes a human in front of a screen, on the same machine, for the length of one process. The service host lifts all three assumptions; the Discord, Microsoft Teams and Telegram channels give places people can talk to it from somewhere they already are.

---

## 1. What it is, and what it is not

**It is** a long-lived process that hosts one or more crews, isolates each run, bounds concurrency, answers a chat channel and — when the configuration exposes crews — A2A peers, and stops without abandoning work in flight.

**It is not a scheduler.** Orkeon ships none, deliberately. A crew that should run every morning is run by the operating system, from the artifact `orkeon forge promote --schedule` produces — a Windows task, a systemd timer or a cron line — which `orkeon forge schedule` installs and `orkeon forge unschedule` removes. The host lays the foundation for one; it does not pretend to be it, and no part of this document should be read as saying otherwise.

The same binary runs three ways: in a terminal, as a systemd unit, as a Windows service. `UseSystemd()` and `UseWindowsService()` are inert outside their supervisor, so nothing is built differently. A daemon you cannot run in the foreground is a daemon you cannot debug.

---

## 2. Configuring it

```json
{
  "Llm": { "BaseUrl": "https://api.deepseek.com", "Model": "deepseek-chat" },

  "Orkeon": {
    "Host": {
      "RunTimeout": "00:30:00",
      "ShutdownGracePeriod": "00:00:20",

      "Crews": [
        {
          "Name": "support",
          "Path": "/srv/orkeon/crews/support",
          "Mounts": [ "/srv/orkeon/out/support:/output:rw" ],
          "Profile": {
            "MaxConcurrentRuns": 4
          }
        },
        {
          "Name": "veille",
          "Path": "/srv/orkeon/crews/veille",
          "Description": "Weekly technology watch: what changed, with sources.",
          "Mounts": [ "/srv/orkeon/out/veille:/output:rw" ]
        }
      ],

      "A2A": {
        "Enabled": true,
        "Port": 5002,
        "Crews": [ "veille" ]
      },

      "Discord": {
        "Enabled": true,
        "TokenEnvironmentVariable": "ORKEON_DISCORD_TOKEN",
        "AllowedUserIds": ["123456789012345678"],
        "ProgressInterval": "00:00:02",
        "GuildIds": [],
        "DefaultCrew": "support",
        "Routes": { "234567890123456789": "veille" }
      }
    }
  }
}
```

The model's key is not in the file either: it comes from `ORKEON_Llm__ApiKey`, set in the service's environment (see *Installing it*), or from the variable the file names instead (`Llm:ApiKeyEnvVar`, and `Llm:Profiles:<name>:ApiKeyEnvVar` per profile — see [configuration](../reference/configuration.md#the-api-key-apikey-apikeyenvvar)), set in that same environment. A host reads the variables of the account it runs as — on Windows its user scope too, never copied into the process: a key you stored in your user environment reaches an `orkeon-host` you start yourself, not one running under a service account. Every key can be overridden the same way — the `ORKEON_` prefix, `__` for `:` — so `ORKEON_Orkeon__Host__RunTimeout=00:10:00` shortens the deadline without touching the file.

**Which providers the hosted crews may use.** A host can offer several LLM providers as named profiles (`Llm:Profiles:<name>`, see [Configuration](../reference/configuration.md#named-profiles-llmprofiles)), and a crew picks one per agent by name. The daemon runs crews it does not control, so it decides which names answer: `Orkeon:Host:LlmProfiles` is an **allow-list**. Unset, every profile the configuration defines is offered; set, only those listed — a crew naming any other one fails to load, and the thread that started it says why. The default profile (the `Llm` section) is always offered, so `"LlmProfiles": ["default"]` keeps every hosted crew on it. The list holds for every role a crew gives a profile — its agents, its tasks, its hierarchical manager (through the manager agent's `llm:` block) — and for the RAG subsystem's `Orkeon:Rag:LlmProfile` too. An entry naming a profile `Llm:Profiles` does not define, or a RAG profile the list leaves out, refuses the start. The startup lines follow the list: the host names the profiles it offers (`LLM profiles offered to crews besides the default: …`), each with where its key comes from, and those it hides on a line of their own (`LLM profiles hidden from crews by the host's allow-list: …`) — so the list is seen at work —, and it warns about a key reference that resolves nothing, on its log and on stderr, for the default and the offered profiles only: a key missing on a profile no crew can name is no reason to warn. Those lines are Information (see the log level below); without a list, every profile is offered and named.

```json
{
  "Llm": {
    "BaseUrl": "https://api.deepseek.com/v1", "Model": "deepseek-v4-flash",
    "Profiles": { "claude": { "BaseUrl": "https://api.anthropic.com/v1", "Model": "claude-sonnet-5" } }
  },
  "Orkeon": { "Host": { "LlmProfiles": [ "default" ] } }
}
```

### The command line

```
orkeon-host [--settings <file>] [--working-dir <dir>] [--mount <physical>:<virtual>:<ro|rw|rwnd>]... [--allow-external-mounts]
```

| Flag | Effect |
|---|---|
| `-s`, `--settings <file>` | The configuration file. Defaults to `./appsettings.json`, resolved against the working directory; a file named here replaces it — the two are never laid one over the other — and one that does not exist refuses the start. |
| `--working-dir <dir>` | Moves there before anything is read, so relative settings and crew paths resolve against it. |
| `-m`, `--mount <spec>` | An extra VFS mount, repeatable. The crew directories are mounted without it (below). |
| `--allow-external-mounts` | Allows an operator `--mount` outside the working directory — also read from `ORKEON_ALLOW_EXTERNAL_MOUNTS=1`. Nothing implies it: the crews' directories and the folders granted to the crews are entries of the daemon, readable wherever they lie, without the flag. |
| `-h`, `--help` / `--version` | Print and exit `0`; they answer first. |

A value is written `--flag value` or `--flag=value`; a short flag takes its value only as the next argument. The host refuses with `78`, before anything starts: an unknown argument (`orkeon-host: unknown argument '<arg>'; see orkeon-host --help`), `-h=x` or `-s=x` included; `--help`, `--version` and `--allow-external-mounts` written with `=` (`orkeon-host: <flag> takes no value.`); an empty attached value (`orkeon-host: <flag>= has an empty value.`); `--settings` (or `-s`) or `--working-dir` given twice; `--settings`, `-s` or `--working-dir` given last, without a value (`orkeon-host: <flag> requires a path.`, `--settings` for `-s`); and a `--mount` or `-m` given last, without a value (`orkeon-host: <flag> requires a value.`).

There are no subcommands. The exit codes are the contract with the supervisor: `0` for a clean stop, `78` (EX_CONFIG) for a configuration refused at start, `1` when the chat channel died.

### `Mounts` — a mount namespace per hosted crew

The two crews above both address `/output`, over two different folders. That is the point of the
key: a team's mounts are its own namespace, not an entry in a shared table.

The host **grants** those folders; the crew does not declare them. `CrewRunner` enters an ambient
`IFileSystemScope` for the run, over a registry composed by `ScopedMountComposition.ForExecution`,
so two crews running at the same time never see each other's mounts. A crew with no `Mounts` keeps
the boot mounts, unchanged.

Two things worth knowing before you use it. Entering a scope **replaces** the mount set rather
than merging with it, so the composed registry carries the boot mounts forward — the Internal ones (`/llm-logs`,
`/sandbox`, `/credentials`, `/credential-files`) and the agent-facing ones, minus any path the crew's own mounts claim — without that, exchange logging and the code sandboxes would fail for the
length of the run, and the check that stops either gaining a second, agent-reachable address would
go with them. A granted folder is an entry of the daemon: it is readable wherever it lies, without
`--allow-external-mounts`. At start, a folder granted to a crew that is malformed or missing refuses the start with `78`
and a line naming the crew (`orkeon-host: crew '<name>' is granted a folder that does not exist: '<mount>'.`), and a `--mount`
outside the working directory, without the flag, is refused with `78` and the run's line, prefixed `orkeon-host: `:
`The mount <root> (<physical>) is outside the directories this run may read: ...`.

`Path` accepts what `orkeon run` accepts: a YAML file, a multi-file crew directory, or an `.ork.ts` script. The host loads it through the same code path, so a hosted crew is exactly the crew a terminal launches. Each crew's directory is **mounted read-only into the VFS automatically**, under a name — `/crews`, then `/crews-1`, `/crews-2`, … for each further directory — and the crew is loaded by that virtual spelling (`/crews/support.yaml` for a file, `/crews-1` for a directory). The loader reads through the virtual file system like everything else in the framework, and a path that only existed on the physical disk would pass the startup probe and then fail on every message. The mount is deliberately *not* identity-mapped: an agent that calls `list_mounts`, or reads any access-denied message, must never be handed the operator's disk layout ([ADR-008](../adr/ADR-008-virtual-paths-are-the-only-currency.md)). A `--mount` of your own claiming `/crews*` is refused at start with exit code 78. One caveat travels with the script form: transpiling `.ork.ts` needs esbuild on the machine, and neither the container image nor a bare service install carries it — a daemon-hosted crew is a YAML crew unless you install esbuild yourself.

### `Files` — the folders of a conversation

Off by default. With `Orkeon:Host:Files:Enabled`, every run of a hosted crew finds two folders: `/inbox`, read-only, what
the conversation was given, and `/outbox`, read-write, what its runs hand back. Both last as long as the conversation: the
next message finds them as the previous run left them. No run is mounted on another conversation's two folders, even on one
crew at once; what else two conversations of one host share is said under **Shared** below.
A run asked over A2A or the host API has no conversation: it gets two empty folders of its own, deleted when it ends. At
the end of a run, the files of `/outbox` it added or changed are listed, hidden files and links left out. Each channel fills
`/inbox` ([Discord](#what-the-discord-channel-listens-to), [Teams](#files-in-teams), [Telegram](#the-telegram-channel)); [the file commands](#the-file-commands) list
and send what `/outbox` holds. Nothing is sent on its own, but what an agent sends with [`chat_attach`](#files-an-agent-sends).

```json
"Files": {
  "Enabled": true,
  "Root": "conversations",
  "MaxFileBytes": 10485760,
  "MaxFilesPerMessage": 10,
  "MaxConversationBytes": 104857600,
  "MaxConversationFiles": 1000,
  "MaxTotalBytes": 2147483648,
  "MaxAttachedFilesPerRun": 10,
  "MaxAttachedMessagesPerRun": 5,
  "MaxAttachedBytesPerRun": 52428800,
  "Retention": "7.00:00:00",
  "AllowedExtensions": [ "pdf", "csv" ]
}
```

- **Where.** `Root` (relative to the working directory of the service) holds one folder per conversation, named by a hash
  of its channel and identifier, open to the account of the service alone on Unix. The setting allows the host itself that
  folder wherever it lies; no agent reaches it but by its own two mounts.
- **Refused at start (`78`).** A `Root` that is, holds or is under any folder the host mounts — a `--mount`, a mount of
  the settings, a crew's folder, a crew's `Mounts` —, links followed on both sides; a mount on `/inbox` or `/outbox`, or
  on a path under them, wherever it is declared; a limit that is not positive; an empty extension. The folders are compared
  without regard to case on Windows and macOS. A bind mount leads where no link shows, and is not seen: do not bind `Root`.
- **Checked again.** A crew that writes in a folder may replace a folder under it by a link: the comparison is made again
  at each run, which is refused, and at each access, so a link made during a run opens nothing either.
- **Shared.** The code index, the document stores and the journal of `edit_batch` serve the whole process. In the run of a
  conversation, `index_codebase`, `incremental_reindex`, `rag_ingest`, `edit_batch` and the searches that ingest what they
  read (`directory_search`, `txt_search`, `pdf_search`, `mdx_search`) refuse `/inbox`, `/outbox`, what is under them, and a
  folder or a pattern that holds them. `file_read`, `grep` and the other file tools read them. What an agent writes itself
  in a shared place — a declared folder such as `/output`, `session_store`, the event hub — is read by the runs that share it.
- **Limits.** A file over a limit, or of an extension `AllowedExtensions` leaves out, is refused alone. A run writes freely
  while it runs: the limits are checked when a file arrives and when a run starts, and a conversation over
  `MaxConversationBytes`, or a host over `MaxTotalBytes`, starts no run until the retention or the operator makes room. A
  file left in a folder of a crew (`/put`) counts in its conversation, in bytes and against `MaxConversationFiles`, until the
  retention deletes that conversation, even once the crew has moved or deleted it; the file itself is the crew's, and
  stays. A conversation with a folder that cannot be listed counts as over its own limit, and stops no other.
- **Retention.** A conversation is deleted `Retention` after its last activity; the check runs at start, then every hour.
  One with a run in progress, or suspended on a question, is kept. A suspended run of the API is resumed by the host
  (`POST /runs/{id}/resume`); a chat run's is resumed outside the host (`orkeon run --resume`), with no conversation.
- **The shell and the code.** An unconfined `shell_command`, or code run on the host
  (`Orkeon:CodeSandbox:AllowHostExecution`), is not bound by the mounts and reads every conversation: the host says so at
  start, and [the confinement](security.md#shell-confinement) is the answer. MCP stdio servers and the process of the
  `agent-cli` provider run as the account of the service too: see [the limits](../reference/limitations.md).
  The code sandbox, `/sandbox`, is one root for every run: no agent reaches it by a path, and only those processes, or a
  shell given a mount that holds the sandbox's folder, cross from one run to another through it.
- **Outside the host.** The two roots are reserved in `orkeon-host` with `Files` on, and nowhere else. A crew that uses
  them runs in a terminal with `--mount ./in:/inbox:ro --mount ./out:/outbox:rw`.

#### `files:` — the folders a crew opens

A crew names the folders people may reach besides `/outbox`, which is always open to download. It chooses **within** what
the operator mounted for it, and opens nothing by default. [The file commands](#the-file-commands) read them.

```yaml
files:
  - path: /output
    download: true
  - path: /output/drop
    upload: true
```

- **Where it is written.** In the YAML of the crew, or the `config.yaml` (else `crew.yaml`) of a crew directory. A script
  has it in a file beside it, `support.files.yaml` for `support.ork.ts`, which holds that key alone and is read without
  running the script; a script without that file opens no folder but `/outbox`. The file beside a YAML crew is not read.
- **When it is read.** At each question, from the file as it stands: a change needs no restart.
- **Refused.** A path under no mount of the crew, under an internal one, under `/crews*`, on `/inbox` or `/outbox`; a
  download where the mount does not grant reading, an upload where it does not grant both writing and creating; a folder
  that is or holds the folder of a crew's definition, or is part of a crew directory, links followed. Case is never a way
  around: paths are compared with the mounts as written, and with what they must not reach whatever the case.
- **An invalid declaration** closes the folders of that crew, all of them, and no other crew's. The log says why, once. A
  block that is malformed in itself also fails the crew's own load; a folder the host refuses does not.
- **`orkeon run --validate`** refuses a malformed block, the one beside a script included. It does not know the host's
  mounts.

The configuration is **validated at start**: no crew under `Orkeon:Host:Crews`, a crew without a `Name` or a `Path`, two crews with one name (compared case-insensitively), a crew path that does not exist, a `MaxConcurrentRuns` below 1, a `RunTimeout` that is zero, negative or beyond about 24.8 days, a negative `ShutdownGracePeriod`, an `LlmProfiles` entry naming a profile `Llm:Profiles` does not define, and — for an enabled channel — an empty allow list, an unset token variable, a `ProgressInterval` that is zero or negative, a `GuildIds` entry or `Routes` key that is not a number, or a `Routes` entry or `DefaultCrew` naming a crew the host does not declare; for Teams, an `AppId`, `TenantId` or `AllowedUserIds` entry that is not a GUID, a `Routes` channel that is not a Teams channel id, a `ServiceHosts` entry that is not a host name, a `SharePointNames` entry that is not a bare tenant name, a `Prefix` that is no listener prefix (or https off Windows), a `CertificatePathEnvironmentVariable` whose variable holds no absolute path; for Telegram, an `AllowedUserIds` entry that is not a numeric user id, a `Mode` or `GroupConversations` that is none of its values, an `ApiBaseUrl` that carries more than a scheme, host and port or is plain `http` beyond the loopback, a `Routes` key that is not a chat id, and, in webhook mode, a `Webhook:Prefix` that is no listener prefix (or https off Windows), a `Webhook:PublicUrl` that is not `https` on port 443, 80, 88 or 8443, or a secret variable that is unset or holds a secret Telegram does not take; on any channel, a room routed twice; for an enabled A2A server, no exposed crew, an exposed crew the host does not declare, a malformed `Host` or `Port`, or a listener beyond the loopback interface with no authentication, and — whatever the A2A switch — an `A2A:EnableServer`, `A2A:Host` or `A2A:Port` key, which the daemon does not read (see [Other agents (A2A)](#5-other-agents-a2a)), and a listener the system refuses — a URL HTTP.sys reserved for no one, a port another process holds (see [Windows](#windows)); and, before any of them, a setting the runner host refuses — a value the configuration binder cannot convert (`"RunTimeout": "abc"`, `"Orkeon:Guardian:Enabled": "oui"`) or that a rule of its section refuses, a key no section carries (`Orkeon:Host:RunTimeoutt`, or one that is no setting any more, `RaggableTree:Exclude`), a section or a component's name it does not know (`Orkeon:Guardain`, a memory provider, a RAG reranker), a log level that is none, an LLM profile it cannot build, a settings file it cannot read, an address that is no address (`RaggableTree:Embedding:BaseUrl`, `Telemetry:OtlpEndpoint`), all refuse the start with exit code 78 — before the service ever reports ready — rather than being discovered one failed run at a time. Every setting the daemon reads is judged then, whether a run uses it or not; the e-mail accounts are the one exception — an account that cannot be read is set aside and reported when a run names it ([when a setting is refused](../reference/configuration.md#when-a-setting-is-refused)).

The start also refuses a `${NAME}` or `%NAME%` reference in a setting the host passes as written, naming the path and never the value, with exit 78 and before any MCP server connects: Orkeon never expands a variable ([the list](../reference/configuration.md#a-variable-reference-is-never-expanded)).

The whole sequence that precedes the start runs under that barrier: the configuration the daemon boots from, its own sections — `Orkeon:Host` with its `A2A`, `Orkeon:Host:Discord`, `Orkeon:Host:Teams`, `Orkeon:Host:Telegram`, and the `A2A` section —, **read once, at start**, and the runner host itself. Each refusal is one line naming the key — or the file, with the line and the position of what its JSON gets wrong — on stderr and, under the Windows SCM, in the Application event log.

Crews are read **once**, at start: there is no directory scan and no reload. Adding a crew is an edit of the file and a restart.

### No secret is ever written here

`TokenEnvironmentVariable` holds the **name** of an environment variable. The token itself never touches the configuration file, a commit, or a container image layer — where it would remain for as long as the image exists, including after someone "removes" it in a later layer. This is the rule the LLM providers already follow, and a bot token, which can read every message a server sends, does not get an exception.

### The profile: one axis, on purpose

| Axis | Default | Why |
|---|---|---|
| `MaxConcurrentRuns` | `4` | A daemon accepting every request that arrives dies under its first burst, and a chat channel makes bursts trivial. |

The profile deliberately carries nothing else: configuration surface that does nothing is
worse than absent.

A request beyond the ceiling is **refused with an answer**, not queued: "we are busy, try again shortly" is something a channel relays to a person; an invisible queue is not. The ceiling is the crew's, whichever way the runs came in: chat conversations and A2A tasks share it.

---

## 3. Isolation

Each run gets its own dependency-injection scope, and each run's per-crew state is released when it ends. Between them they carry the defence against the risk the gateway design calls its most serious: state leaking between conversations.

Two mechanisms, stated precisely. The **scope** is what isolates the scoped services — the crew repository above all, so one conversation's crew is never resolvable from another's run. The **release** is what keeps the process-wide services honest: every message loads a fresh crew with a fresh id, and the memory service and provider registry drop their entry for it when the run ends — otherwise a daemon accumulates one per conversation, forever. Memory outliving a hosted run is impossible by construction — there is no flag to get wrong.

Each run also carries its own deadline (`RunTimeout`). A daemon has nobody watching to press Ctrl-C, so a run with no timeout is a stuck daemon waiting on a model that will never answer.

---

## 4. The gateway

A message becomes a run in a fixed order: **authorize, route, acknowledge, work.**

**Authorize first.** A sender who is not on the allow list never reaches a crew, never costs a token, and never appears in a log as an accepted request. They are told, because silence looks like a broken bot.

> **An empty allow list denies everyone**, and the channel refuses to start rather than answering nobody in silence. The opposite default is how a bot invited to a public server ends up spending someone's API budget on strangers.

**Route.** The host ships one strategy: **a thread is a run**, and **the room picks the crew**. A thread opened in a Discord channel listed under `Discord:Routes` (channel id → crew name) starts that crew; a thread anywhere else starts `Discord:DefaultCrew` — the first crew of `Orkeon:Host:Crews` when it is unset. In the example above, threads of the channel `234567890123456789` reach `veille`, and every other channel's reach `support`. A hosted crew no room reaches is named by a warning at startup. Channel ids are what Discord shows with Developer Mode on (right-click the channel → Copy Channel ID); a thread inside a forum channel follows the forum's route. When the host does not know a thread's channel yet, it asks Discord; unanswered, the message is refused with a sentence and starts no crew. It is the mapping a person can predict without being told — `#billing` answers billing, and what happens in this thread is one job — and it gives parallelism without inventing a notion of session anyone has to learn. A second message in a running thread is refused with an explanation rather than starting a second run whose answers nobody could tell apart.

**Acknowledge.** Every chat platform's response window is measured in seconds; a crew is measured in minutes. The acknowledgement rides on **admission**: it goes out the moment the run's slot is reserved — still before any crew work, and carrying the stop button, so a run can be interrupted from its first second. A refusal (unknown crew, busy) is answered without an acknowledgement: "working on it" plus a Stop button, followed by "we are busy", would be a promise retracted by its own next line — with a button attached to nothing.

**Work**, reporting as it goes. The final answer is posted in the thread, cut to Discord's 2,000 characters (with a `…(truncated)` marker); an empty answer reads `(no output)`. With [`Files`](#files--the-folders-of-a-conversation) on, the answer ends with the files of `/outbox` the run added or changed and did not send as they are, whose place is reserved before the text is cut, and an answer that is cut is kept whole as `/outbox/reply-<run id>.md`, before the conversation is free for its next message; when a limit refuses it, the answer says so. A success, a failure, a stop and a run that waits for an input end alike. The files are named, never sent unasked by the host. Progress is **throttled** (`ProgressInterval`, 2 seconds by default on Discord, 5 on Teams and Telegram): a run emits an event per agent thought and per tool call, and relaying each one would exhaust Discord's per-channel rate limit inside a single crew. The last suppressed update is flushed just before the final answer, so a run does not end on a view several steps stale.

### What the Discord channel listens to

Messages **inside a thread**, from people: a message posted in a plain channel is ignored, and so is every message from a bot and every message Discord writes itself (a pin, a join, a rename). The client connects with the `Guilds`, `GuildMessages` and `MessageContent` intents — `MessageContent` is a privileged intent, to be switched on for the bot in the Discord developer portal, or every message arrives empty. `AllowedUserIds` is the only access control: `GuildIds` chooses where the slash commands are registered, it does not restrict who may talk to the bot. The bot's messages mention nobody: an `@everyone` in an answer is plain text.

**Files.** Without [`Files`](#files--the-folders-of-a-conversation), none is taken: a message with attachments runs on its text alone, and the acknowledgement names the files left out. A message with no text and no file taken starts no agent and is answered with a sentence. With `Files` on:

- **Reception.** The files are downloaded once the run is admitted and acknowledged, under its deadline, so `/stop` stops a download too. They come from `cdn.discordapp.com` alone, over HTTPS, with no redirection and without the bot token; their signed address is neither kept nor logged. The announced size refuses a file early, and the bytes are counted as they come. A file already kept, by its Discord identifier, is not kept twice.
- **Refusals.** A file over a limit, past `MaxFilesPerMessage`, of an extension not taken, or that cannot be read is left out alone; the answer names each with its reason. The run goes on with the rest. When nothing arrived and the message has no text, no agent runs.
- **What the crew reads.** A block follows the person's text: the path, type and size of the message's files, the latest 20 earlier ones, and `/outbox`. A message of files without text asks the crew to process them. There is no prompt variable and the content is never inserted; the names are made safe, quoted and bounded, so none forges a line of the prompt, and the block tells the model they are data. What a file holds is as trustworthy as the person who sent it: an agent that reads it may meet instructions there, so give a crew open to strangers no tool you would not give them.
- **Images.** The png, jpeg, webp and gif files of the message are shown to each task of the run, when the agent's model is known to read images ([the rule and its bounds](../guides/multimodal.md#the-images-of-a-run)); those of earlier messages are named by their path alone. The answer ends with the images an agent was not shown, with who and why.
- **Scopes.** An agent whose [`filesystem:`](vfs-compliance.md#agent-file-system-scope) leaves `/inbox` out does not read the files; the log says so at each run.
- **Left out.** Stickers and forwarded messages are ignored: a person posts the file itself.

### The Microsoft Teams channel

`Orkeon:Host:Teams` (off by default) runs beside Discord or alone; each channel has its own allow list, routes and default crew. `DefaultCrew` and `ProgressInterval` work as on Discord; progress is spaced by 5 seconds by default. Teams calls the bot, so this channel **listens**: `POST /api/messages` on its own prefix.

```json
"Orkeon": {
  "Host": {
    "Teams": {
      "Enabled": true,
      "AppId": "11111111-2222-3333-4444-555555555555",
      "TenantId": "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
      "SecretEnvironmentVariable": "ORKEON_TEAMS_APP_SECRET",
      "AllowedUserIds": [ "99999999-8888-7777-6666-555555555555" ],
      "Prefix": "http://localhost:3978/",
      "Routes": [ { "Channel": "19:abc123@thread.tacv2", "Crew": "veille" } ]
    }
  }
}
```

**What you set up at Microsoft.** A single-tenant application registration with a client secret, an Azure Bot using it with the Microsoft Teams channel enabled and `https://<your host>/api/messages` as messaging endpoint, and a Teams app carrying the bot, installed in the team or the chat. `AllowedUserIds` are Entra **object ids**. `Routes` is a list because a Teams channel id contains `:`, which a configuration key cannot hold; `Channel` is the id alone, without the `;messageid=…` of a thread.

**TLS ends in front of the host.** Microsoft calls over HTTPS only. Put a reverse proxy that holds the certificate in front of the loopback prefix and forward `/api/messages` alone, with `Host: localhost:3978` — the listener answers only the host name of its prefix. In a container, or when the proxy keeps the original `Host`, use `http://+:3978/`; the start then warns that only the proxy may reach that port. An `https://` prefix is accepted under Windows alone, with a certificate bound to the port (`netsh http add sslcert`). A prefix that cannot be bound refuses the start. The listener bounds the concurrent requests (64) and the time a body takes (10 seconds), not the connections or their headers: let the proxy limit those.

**Every request is proven before its body is read.** The bearer token must be signed (RS256) by a key of the Bot Framework's OpenID metadata, issued by `https://api.botframework.com`, for `AppId`, within its lifetime (five minutes of skew), and carry one `serviceurl` claim; otherwise `401`. Signing keys are read from a fixed address, cached twelve hours and trusted twenty-four at most; without keys nothing is accepted (`503`). Then the content type and the size (256 KB) are checked, and the body is held to the token: the same `serviceUrl`, a signing key endorsed for `msteams`, and `TenantId` — otherwise `403`. Nothing turns these checks off.

**Replies go to the validated service only.** The `serviceurl` claim must be `https` on a host Microsoft publishes for Teams, or one named by `ServiceHosts`; redirects are not followed. The bot's own token is obtained with the client credentials, cached until shortly before it expires, and neither it nor the secret is logged. The national clouds (GCC High, DoD, 21Vianet) use other issuers and sign-in addresses and are not supported.

**A thread is a run** here too: in a team's channel, the thread; in a personal or group chat, the whole chat. In a channel Teams delivers only the messages that **mention the bot** (unless the app was granted more), and the mention is removed. A message without an Entra object id, from another bot, or empty is ignored, while a file sent alone is answered as on Discord — except in a team's channel, where Teams gives a file only as a link in the HTML copy of the message, which is not read; an activity delivered twice runs once. The request is answered at once, and the run goes on. Answers are cut to 20,000 characters. HTML in an answer is escaped outside code, so `List<string>` shows literally and no image tag is rendered; a Markdown image becomes a plain link. A final reply is retried when the connection fails, when the bot's sign-in fails for a transient reason, and on HTTP 412, 429, 502, 503 and 504.

#### Files in Teams

With [`Files`](#files--the-folders-of-a-conversation) on, files pass **in the personal chat with the bot only**: Teams gives a bot no file elsewhere. In a channel or a group chat, `/files`, `/get` and `/put` are answered with that sentence, and so is a message whose files Teams announces; an agent's `chat_attach` is refused there with it. With `Files` off, the commands answer that they are off on this host, and a message's files are named as left out.

```json
"Files": { "Enabled": true },
"Teams": {
  "SharePointNames": [ "contoso" ],
  "CertificatePathEnvironmentVariable": "ORKEON_TEAMS_CERTIFICATE_PATH"
}
```

**The manifest of the Teams app** (the entries for files, beside yours):

```json
{
  "bots": [ { "botId": "11111111-2222-3333-4444-555555555555", "scopes": [ "personal" ], "supportsFiles": true } ],
  "authorization": {
    "permissions": {
      "resourceSpecific": [ { "name": "File.ReadWriteSelected.User", "type": "Application" } ]
    }
  }
}
```

`supportsFiles` lets people send files to the bot. The resource-specific permission is what Microsoft announces for the application token: manifests accept it from **2027-01-15** (Teams refuses the manifest before), and the app must be published with it by **2027-03-01**. `File.ReadSelected.User` downloads only; `File.ReadWriteSelected.User` uploads and covers downloads. It gives no access by itself: only to a file a person sent the bot or accepted.

**Grant the application nothing else on SharePoint.** It needs no `Sites.*` and no `Files.*` permission of Graph or of SharePoint. With one, its token would open every file that permission covers, and the address the host reads comes from what a person's client sent: whoever could write that address would have the host read, for the crew, a file nobody shared with it. The path rule below narrows that to files; it cannot tell one file from another.

**The certificate.** SharePoint takes the application's own token, obtained with a certificate; Microsoft refuses a client secret there (the bot keeps its secret for its replies). `CertificatePathEnvironmentVariable` names the environment variable that holds the absolute path of a PEM file: the certificate and its unencrypted RSA private key, its public half registered on the application `AppId`. Keep it in a folder of its own: the host mounts that folder read-only where no agent sees it ([credential files](vfs-compliance.md#internal-roots-and-privileged-access)), and says at start when it cannot. It is read again for each token. A variable that holds no absolute path refuses the start.

**Without a certificate.** Until 2027-03-01 (UTC), the addresses Teams gives that carry a `tempauth` parameter work without a token, and the host uses them so; the start warns. After that date every file of SharePoint is refused with the reason, and the text of the messages still runs; a picture pasted in the message comes from the Bot Connector and needs no certificate. The same addresses serve when the certificate cannot sign in.

**Where files come from and go.** Microsoft's pages do not list the hosts, so the host names them: `SharePointNames` `contoso` is `contoso.sharepoint.com` and `contoso-my.sharepoint.com`, and no other. Empty, no file is exchanged and the start warns. The pictures of a message are shown to the crew as [on Discord](#what-the-discord-channel-listens-to). A picture pasted in a message comes from the Bot Connector the message came from, under `/v3/attachments/`, with the bot's token. Always HTTPS on the default port, no redirection, the address exactly as Teams wrote it, a token asked for that host alone and sent to it alone, a file of `TenantId` alone, the bytes counted as they come; no address and no token is logged. Teams announces no size: a file too large is refused as it comes.

**Which paths.** Microsoft documents no path and asks that the address be used exactly as received, so the rule is the narrowest that still takes the forms seen. A download is a file's own path, `_layouts/15/download.aspx`, or `_api/v2.x/drive(s)/…/content`; an upload is `_api/v2.x/drive(s)/…/uploadSession` on the `-my` host alone. SharePoint's other pages and interfaces (`_api`, `_layouts`, `_vti_*`, `_admin`, `_catalogs` and their like), an empty or dot segment, and an encoded separator or a double encoding are refused, with no request made and no token asked for. Were Microsoft to use another form, the file is refused with the reason.

**Commands.** Typed as messages: `/files [folder]`, `/get <path>`, and `/put <folder>` on a message that carries one file. The answer is a message of the chat.

**Sending.** Every file, whether of `/get` or of `chat_attach`, is **offered by a consent card** first; `chat_attach` gets `awaiting_consent` and the run does not wait. Accepted, the file is put in the person's OneDrive at the address Teams gives (checked like any other), and shown by a file card. An offer is open for an hour, to the person it was made to, in the chat it was made in, and is sent once: an answer that is replayed, forged, late, or from someone else is refused and said. At most 10 offers wait in a chat and 256 on the host. They are kept in memory: **a restart loses them**, and the card says so. At most 25 MiB a file, the host's own bound; no empty file. A file changed since it was offered (size or date) is not sent: ask for it again. When the sign-in, SharePoint or the wait for others' files fails, the card may be accepted again for what is left of its hour. The content is held in memory during the upload: one file at a time per person, four on the host, each waiting a minute at most for its turn.

**What the Microsoft pages leave unknown**: the full list of the hosts, the largest file, how long an address lives. A national cloud's SharePoint is not supported. The host neither calls Graph nor reads the files of channels ([ADR-021](../adr/ADR-021-chat-tool-family.md)).

### The Telegram channel

`Orkeon:Host:Telegram` (off by default) runs beside the other channels or alone, with its own allow list, routes and default crew. It is a bot of the [Telegram Bot API](https://core.telegram.org/bots/api). `DefaultCrew` works as on Discord; progress is spaced by 5 seconds by default.

```json
"Orkeon": {
  "Host": {
    "Telegram": {
      "Enabled": true,
      "TokenEnvironmentVariable": "ORKEON_TELEGRAM_TOKEN",
      "AllowedUserIds": [ "123456789" ],
      "Mode": "LongPolling",
      "DefaultCrew": "support",
      "Routes": { "-1001234567890": "veille" },
      "GroupConversations": "Group"
    }
  }
}
```

**What you set up at Telegram.** Talk to [@BotFather](https://t.me/BotFather): `/newbot` creates the bot and gives its token, which goes in the environment variable `TokenEnvironmentVariable` names, never in the file. `AllowedUserIds` are **numeric user ids**, never `@usernames`, which change hands. `Routes` maps a numeric chat id (negative for a group) to a crew. Both numbers are in the updates the bot receives, or given by a bot such as `@RawDataBot`. In a group the sender is checked, not the group. A token Telegram refuses stops the host with `78`, once the channel has connected.

**A conversation is a run.** A private chat is one conversation; in a forum, each topic is one; a group without topics is one, or, with `GroupConversations: "ReplyChain"`, holds one per chain of replies: a message that replies to none of a known chain opens a new one. The chains are held in memory (20,000 messages at most): after a restart, a reply to an old message opens a new conversation. In a group, the bot's answers reply to the message they answer.

**Privacy mode.** BotFather turns it on for a new bot: in a group, the bot then receives the commands meant for it (`/status@your_bot`) and the replies to its messages, so do not count on a bare `@mention` reaching it. Turning it off (`/setprivacy`, then add the bot to the group again), or making the bot an administrator, hands it **every message of the group**: what people who are not on the allow list write reaches the host, and every message of an allowed person becomes a prompt, whether it was meant for the bot or not. Leave it on unless you want exactly that. In a group, a sender who is not on the allow list is answered only when they address the bot (a command that names it, a reply to it, a mention); otherwise they are ignored.

**Commands.** `/status` and `/stop`, plus `/files`, `/get` and `/put` with [`Files`](#files--the-folders-of-a-conversation) on, are registered with `setMyCommands`, so a client offers them. `/start` and `/help` answer as `/status`; a command naming another bot (`/stop@other_bot`) is ignored; another `/word` is a prompt. Telegram has no message for one person alone: a command is answered **in the chat**, where everyone there reads it, files sent by `/get` included. In a `ReplyChain` group, `/status`, `/stop` and the file commands act on the chain they reply to. The **Stop button** is an inline keyboard under the acknowledgement: it stops the run it was posted for, its answer is shown to the person who pressed it alone (`answerCallbackQuery`), and a button left behind says that its run has ended.

**Replies.** The acknowledgement is the message progress edits; the final answer is a new message, so the person is notified. Markdown becomes Telegram's HTML subset (a heading is bold, a table is preformatted), cut into messages of 4,096 characters at most, four for an answer; a message whose HTML Telegram refuses is sent again as plain text. Link previews are off. An answer being sent when the host stops is still sent, within the time the host gives its channels. The bot sends one message a second in a chat, and on a `429` waits as long as `retry_after` asks, up to five minutes, three times at most.

**Files.** With [`Files`](#files--the-folders-of-a-conversation) on, a document, a photo (at its largest size), an audio or voice message, a video, a video note or an animation goes to `/inbox`; stickers are ignored. Files sent together as an album are one message. `/get` and `chat_attach` send documents; `/put <folder>` is the caption of the message carrying the file. A bot downloads 20 MB at most and sends 50 MB at most.

**Long polling or webhook.** `LongPolling` (the default) asks Telegram for updates (`getUpdates`): no public address, works behind NAT. One process polls per token: a second one gets `409`. At every start in this mode the channel calls `deleteWebhook`, so a deployment that leaves webhook mode starts cleanly. `Webhook` has Telegram call the channel's own listener:

```json
"Telegram": {
  "Mode": "Webhook",
  "Webhook": {
    "Prefix": "http://127.0.0.1:8088/telegram/",
    "PublicUrl": "https://bot.example.org/telegram",
    "SecretEnvironmentVariable": "ORKEON_TELEGRAM_WEBHOOK_SECRET"
  }
}
```

Telegram calls HTTPS only, on ports 443, 80, 88 and 8443: put a reverse proxy that holds the certificate in front of `Prefix`, and forward the path of the prefix alone, with the `Host` of the prefix (or listen on `http://+:8088/telegram/`, and let only the proxy reach the port). `PublicUrl` is what `setWebhook` gives Telegram. The secret variable holds 1 to 256 letters, digits, `_` or `-` (`openssl rand -hex 32` makes one): a request whose `X-Telegram-Bot-Api-Secret-Token` header does not carry it is refused with `403` before its body is read. The listener takes 32 requests at once and 1 MiB a body, and answers Telegram before the run starts. A prefix that cannot be bound refuses the start; an `https://` prefix is accepted under Windows alone.

**Telegram keeps undelivered updates 24 hours.** A host down for longer loses the messages sent meanwhile.

**Your own Bot API server.** `ApiBaseUrl` points at [`telegram-bot-api`](https://github.com/tdlib/telegram-bot-api) (it needs its own `api_id` and `api_hash`): scheme, host and port, no path, plain `http` on the loopback only, since the token is part of every request. Its `--local` mode is **not supported**: the limits stay 20 MB down and 50 MB up.

### Commands

`/status` and `/stop` are, on Discord, **registered slash commands** — Discord's client autocompletes them, and the reply is **ephemeral**: a status poke or a refusal is the invoker's business, not one more line in everyone's thread. They are registered at connect time: globally when `GuildIds` is empty (no configuration, but Discord caches global commands for up to an hour), or per named guild (immediately available — the dev loop). On Discord the gateway does not parse message text for them: a literal `/stop` typed as plain text is a prompt like any other. On Teams, a message that is `/status` or `/stop` and nothing else (the mention aside) is the command, answered in the thread; there is no stop button. On Telegram they are registered commands and there is a stop button ([The Telegram channel](#the-telegram-channel)).

| Command | Effect |
|---|---|
| `/status` | What this conversation is running, and since when. |
| `/stop` | Stops this conversation's run. The **Stop button** is the same invocation with a different finger — same allow-list check, same wording back. |
| `/files [folder]` | `Files` on: the files of the conversation's folders and of those the crew opens. |
| `/get <path>` | `Files` on: sends one file (on Teams, offers it). |
| `/put <file> <folder>` | `Files` on: keeps a file in a folder the crew opens to uploads (on Teams and Telegram, `/put <folder>` on the message that carries the file). |

Every path is gated by the `AllowedUserIds` of its channel. That includes the button: a click from someone off the list is refused, to that person alone, instead of stopping the run.

#### The file commands

Registered on Discord when [`Files`](#files--the-folders-of-a-conversation) is on, and not otherwise. On Teams they are typed as messages, in the personal chat ([Files in Teams](#files-in-teams)). On Telegram they are registered and answered in the chat ([The Telegram channel](#the-telegram-channel)). On Discord they answer ephemerally: what `/get` sends is seen by the person who asked alone.

- **Where.** In a thread: its channel, asked of Discord after the first answer, chooses the crew. Elsewhere, or when the channel cannot be known, the command is refused, and the default crew never stands in.
- **What is open.** `/outbox` is always listed and sent. `/inbox` is listed and not sent back: the person has what was sent, and a file taken back from the channel must not come out again by the bot. The rest is what the crew's [`files:`](#files--the-folders-a-crew-opens) declares, read at each command. Hidden files, links, and other mounts under an opened folder are left out. A listing reads at most 1,000 files per folder.
- **Paths.** A path is typed whole, from `/`, with one reading: `..`, `.`, an empty segment, a backslash or a control character is refused. It is held to the declaration and to the virtual file system; a path that is forbidden is answered as one that is not there. The client completes with at most 25 paths of 100 characters; a longer one is typed by hand. Nothing is completed for a person off the allow list.
- **Sizes.** Discord's own limit of the moment, and 24 MiB at most in one request, ten files a message; a larger file is named and not sent. One `/get` at once for one person, and four for the host: the next is asked to try again. In a thread, the bot needs the **Attach Files** permission. On Telegram, 50 MB a file.
- **During a run.** The three commands work. The run does not hold the conversation's files, so a command waits only for another one, never for a file that is arriving. `/get` sends a copy read at once, after judging the path again; a file that grows meanwhile is refused, and one rewritten under the same size may come as it stood halfway.
- **`/put`** starts no run. The file is kept under the limits of any received file, never over another, and not twice in one folder for one Discord file; it has two minutes to arrive, and the folder is judged again once it has: one the crew closed meanwhile, or replaced by a link, takes nothing. An agent sees it when it looks in that folder.
- **Who sees.** A declared folder such as `/output` belongs to the crew: what one thread leaves there, the crew's other threads read.

#### Files an agent sends

With `Files` on, an agent that lists `chat_attach` sends files to the thread its run answers, visible to everyone there ([ADR-023](../adr/ADR-023-chat-attach-tool.md)).

- **What.** Exactly what `/get` would send, by the same checks: `/outbox` and the folders the crew declares `download`. Never `/inbox`. A forbidden file is answered as one that is not there. An agent whose `filesystem:` scope leaves a folder out sends nothing from it.
- **Where.** The conversation of the run and no other: the tool takes no address. Agents the run starts (sub-agents, spawned agents, background work) share it and its counts, until the run ends. Without a conversation, or after the run, the call fails and the run goes on.
- **How much.** `MaxAttachedFilesPerRun`, `MaxAttachedMessagesPerRun` and `MaxAttachedBytesPerRun` bound one run, all its agents together; the channel's own limits apply besides. What passes a cap is refused and named with its setting.
- **What comes back.** Per file: `sent`, `too_large`, `refused` or `awaiting_consent`, with the reason. On Teams a file of the personal chat is `awaiting_consent` ([Files in Teams](#files-in-teams)).
- **When it stops.** `/stop` and the run's deadline end the sending: the rest is not sent. What was posted stays posted.

---

## 5. Other agents (A2A)

The chat channel is one way in; [A2A](../reference/a2a-conformance.md) is the other. Turned on, the host serves an agent card and takes tasks from other agents — another Orkeon process, or any client of the same REST dialect — and **each crew it exposes is one skill**. A task is a **run of that crew**, exactly what a chat message is: the task's `input` is the run's need, and it goes through the same runner — under the crew's mounts, inside its `MaxConcurrentRuns`, under `RunTimeout`, logged with its origin (`a2a:<task id>`), drained on stop.

| `Orkeon:Host:A2A` key | Default | Effect |
|---|---|---|
| `Enabled` | `false` | Serves the exposed crews over A2A. Off, the host listens on no port. |
| `Host`, `Port` | `http://localhost`, `5002` | The listener. `http://+` listens on every interface. |
| `Crews` | none | The crews other agents may run, by name. Exposing is a choice per crew, like a chat route: a crew left out is invisible — absent from the card, and a task naming it fails like any unknown skill. |

**What a peer sees.** `GET /.well-known/agent.json` lists one skill per exposed crew: its `id` and `name` are the crew's `Name` as `Orkeon:Host:Crews` declares it, its `description` the crew's `Description` key when the configuration gives one. The card comes from the configuration, not from loaded crews: the daemon loads a fresh crew for every run and keeps none in between, so there is no agent directory to read — and none is kept. The card's own identity is read from `A2A` as for any Orkeon A2A server (`AgentName`, `AgentDescription`, `AgentVersion`, `Organization`, `ContactUrl`).

**What a task does.** `POST /a2a/tasks/send` (or `sendSubscribe`) whose `skillId` is a published id — exactly, case included — runs that crew on `input`; the request's `metadata` become the run's variables. The answer:

- the run finishes → `Completed`, `output` is the crew's answer;
- the run fails → `Failed`, `error` is the sentence a chat thread gets — the run id to look up in the host log, never the detail (paths, endpoints) the log keeps;
- the crew is at its `MaxConcurrentRuns` — chat conversations and A2A tasks counted together → `Failed`, saying so; a task is never queued;
- `DELETE /a2a/tasks/{id}` stops the run, and the task answers `Cancelled`; a run past `RunTimeout` answers `Cancelled` too, saying it timed out;
- the host is stopping → `Failed`, `error` saying "The host is stopping: this run was not started. Send it again once the host is back." — nothing was loaded, no model was called;
- a `skillId` the card does not publish → `Failed`, naming the published skills; an empty `input` → `Failed` too.

**Following a task.** `sendSubscribe` streams the run as server-sent events: `Working`, then one `Working` update per line a chat thread reads — `Running '<crew>'…`, then `✔ <role> — step N done` for each finished task — the line in its `message` (`partialOutput` stays the output), then the final state and `[DONE]`. Nothing follows the final state; a peer that leaves mid-run reads no more of it, and the run goes on to its end.

`GET /a2a/tasks/{id}` answers `501`: the daemon keeps no task records.

**Security.** The `A2A:Security` section of the same file applies as written — `ApiKey` (the accepted keys named by `ApiKeySecretNames`, read from `ORKEON_<NAME>`), `Bearer` (Azure AD or OIDC), mutual TLS — see [Security](security.md#a2a-mutual-tls). The card stays public; the task endpoints require the credential. Without an `ApiKey` or `Bearer` scheme (the loopback default, or mutual TLS alone, whose certificate a browser presents on its own) the listener refuses what a web page could forge: a `POST` without `Content-Type: application/json` answers `415`, a `Host` header that does not name the listener (DNS rebinding) `421`. The start is refused with exit code 78 when the section exposes no crew, or a crew `Orkeon:Host:Crews` does not declare; when `Host` is not an `http://` or `https://` host name or `Port` is outside 1–65535; and when the host listens beyond the loopback interface (anything but `localhost`, a `127.x.x.x` address or `[::1]`) while `A2A:Security` declares neither an authentication scheme nor mutual TLS. `A2A:EnableServer`, `A2A:Host` and `A2A:Port` — the C# hosts' switches — are refused too, naming their `Orkeon:Host:A2A` replacements: the daemon reads only its own.

```json
{
  "A2A": {
    "Security": { "AllowedAuthSchemes": [ "ApiKey" ], "ApiKeySecretNames": [ "A2A_PEER_KEY" ] }
  },
  "Orkeon": { "Host": { "A2A": { "Enabled": true, "Host": "http://+", "Port": 5002, "Crews": [ "veille" ] } } }
}
```

A peer then sends `Authorization: ApiKey <key>`, the key being the value of `ORKEON_A2A_PEER_KEY` in the service's environment.

**Order.** The A2A server starts after the MCP servers are connected — a task loads a crew, whose tools must be there — and before the chat channel, so it stops after the drain: a run in flight during the grace period still delivers its answer to the peer that asked, while a task that arrives during that grace is refused — the host is stopping — and starts nothing.

---

## 6. Installing it

### systemd

[`deploy/systemd/orkeon-host.service`](https://github.com/orkeon/orkeon/blob/main/deploy/systemd/orkeon-host.service).

```bash
sudo cp deploy/systemd/orkeon-host.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now orkeon-host
journalctl -u orkeon-host -f
```

`Type=notify`, because the host reports readiness once its configuration has been accepted — every crew path probed, every option validated — rather than when the process starts. Otherwise systemd would call a host that failed to read its configuration "started" for as long as it took to exit.

`Restart=on-failure`, not `always`, and `RestartPreventExitStatus=78`: a configuration the host refuses — no crew, a path that does not exist, an empty allow list, an unset token variable — exits 78 (EX_CONFIG) *before readiness*, and restarting on it every ten seconds would bury the one message the operator needs to read. A crash exits non-zero and does restart; a channel that dies takes the host down with exit 1 for the same reason — a daemon that exists to be reachable must not survive its own deafness with a clean status.

The health probes of the [host API](../reference/host-api.md) (`GET /healthz`, `GET /readyz`, off unless `Orkeon:Host:Api:Enabled`; closed to browser origins unless `Orkeon:Host:Api:Cors` lists them, see [browser clients](../reference/host-api.md#browser-clients)) are what a Docker `HEALTHCHECK` or a Kubernetes probe calls; systemd keeps `Type=notify` as its own readiness.

There is deliberately **no `WatchdogSec`**: the .NET systemd integration sends `READY=1` and `STOPPING=1` and no watchdog keepalive, so arming one would make systemd kill a healthy host on its first missed — never-sent — ping.

`TimeoutStopSec` is deliberately longer than `ShutdownGracePeriod`, so runs in flight get their grace before systemd loses patience. **Raise one without the other and the one left behind stops meaning anything.** On a stop the host first closes admission: **from that moment no run starts** — a chat message or an A2A task that arrives during the grace is answered "The host is stopping: this run was not started. Send it again once the host is back.", without an acknowledgement or a Stop button, and an A2A peer reads it as `Failed`; nothing is loaded, no model is called. It then waits up to `ShutdownGracePeriod` for the runs in flight — the channel and the A2A server stay up meanwhile, to deliver their answers, and `/status` and `/stop` keep answering —, then stops every one of them and gives them five more seconds to wind down; the generic host's own shutdown budget is set to the grace period plus ten seconds to cover both.

The log is quiet by default: the runner host logs at **Warning**, so the Information lines — each hosted crew at start, each run started and finished, the Discord connection — only appear once the settings raise the level, for instance `"Logging": { "LogLevel": { "Orkeon": "Information" } }`. A level is one of `Trace`, `Debug`, `Information`, `Warning`, `Error`, `Critical`, `None`, any case: another word refuses the start with exit code 78, naming its key.

Secrets go in `/etc/orkeon/orkeon-host.env`, readable only by the service user. The unit file stays free of them.

### Windows

The **full** archive (`orkeon-<version>-win-x64.zip` — not the CLI zip) carries
the daemon and its deployment assets. The real executable is
`libexec\orkeon-host\orkeon-host.exe`; `bin\orkeon-host.cmd` is a terminal
wrapper — never register the wrapper with the SCM. The registration script
ships in the archive's `deploy\windows\` folder.

Two channels install the same service. The quickest is the dedicated
**per-machine MSI** — `orkeon-host-<version>-win-x64.msi`, a separate product
from the per-user CLI MSI — which lays out the same paths and registers the
same service declaratively (double-click, or `msiexec /i ... /qn`). Everything
below about the account, the paths, secrets, recovery and the event log holds
for both channels; only the registration mechanics differ.

The MSI is **not code-signed**. Windows shows *"Windows protected your PC"* with an unknown
publisher when you double-click it — **More info** → **Run anyway** — and the elevation
prompt names no publisher either. Check the file first, against `SHA256SUMS.msi` and its
build attestation: [Verify what you install](../guides/verify-what-you-install.md).

For the script channel: extract the archive under `C:\Program Files\Orkeon`,
put your configuration under `C:\ProgramData\Orkeon` (the mirrors of
`/opt/orkeon` and `/etc/orkeon`), and run the bundled script — those paths are
its defaults:

```powershell
.\deploy\windows\install-service.ps1 -EnvironmentSecrets @{ ORKEON_DISCORD_TOKEN = '...' }
Start-Service -Name Orkeon
```

The service runs as the virtual account `NT SERVICE\Orkeon` — the mirror of
the unit's `User=orkeon`: no password to manage, its own SID, Modify on
`ProgramData\Orkeon` and read-only everywhere else. The registration passes
`--working-dir C:\ProgramData\Orkeon`, so relative paths in the settings file
— crew directories included — resolve there, the mirror of
`WorkingDirectory=/var/lib/orkeon`. (A Windows service is born in `System32`;
the flag is how it leaves it.)

No password is ever passed for that account, and that is a requirement rather
than a convenience: the SCM demands a *NULL* password for a virtual account,
and an *empty* password is a different value. Give it the empty one and it
validates the name down the ordinary-account path and refuses it with error
1057, *the account name is invalid or does not exist* — about a name that is
perfectly valid. The MSI channel never meets this (its `ServiceInstall` table
leaves the password null); the script matches it by omitting `password=`
altogether. Registration also sets the service SID type
(`sc.exe sidtype Orkeon unrestricted`); `restricted` is the next hardening
step, untested here.

Secrets go in the service's own `Environment` value (`REG_MULTI_SZ` under the
service key) — `-EnvironmentSecrets` writes it — which only the SCM reads and
only administrators open: the closest mirror of `EnvironmentFile`. Restart the
service after changing them, same contract as systemd.

Recovery mirrors the systemd policy as closely as the SCM allows: restart on
crash twice, then stop. The SCM cannot filter exit codes, so there is no
equivalent of `RestartPreventExitStatus=78` — but a refused configuration ends
in an orderly stop, which crash-only recovery never restarts, and the refusal
is written to the **Application event log** (source `Orkeon`), the one place a
service operator actually reads. `install-service.ps1 -Uninstall` removes the
service and leaves `ProgramData\Orkeon` to you.

With A2A enabled, the listener goes through HTTP.sys, which lets an account that
is not an administrator listen only on a URL prefix reserved for it: the prefix
`Orkeon:Host:A2A` describes — `Host`, `Port` and a final slash,
`http://localhost:5002/` by default, `http://+:5002/` for every interface. The
script reserves it when it registers the service:
`install-service.ps1 -A2AUrlPrefix http://+:5002/` runs `netsh http add urlacl`
for `NT SERVICE\Orkeon` (a reservation the service already holds is kept; one
another account holds fails the registration), records the prefix under the
service key, and `-Uninstall` — or a re-registration — removes it. Run the
script again with the new prefix after changing `Host` or `Port`. The MSI
reserves nothing: it installs before any configuration exists, so it cannot know
the prefix — its closing screen gives the step, to run once as an administrator:

```powershell
netsh http add urlacl url=http://+:5002/ user="NT SERVICE\Orkeon"
```

A service started without its reservation does not crash: the start is refused
with exit code 78, and the Application event log carries the exact command,
prefix and account included. Any other refusal of the listener — a port another
process holds, a port under 1024 without the privilege — names the prefix and
`Orkeon:Host:A2A:Port`.

### Container

[`deploy/Dockerfile.host`](https://github.com/orkeon/orkeon/blob/main/deploy/Dockerfile.host). The token is passed by name at run time, never baked into a layer. The image keeps the license and the third-party notices of what it redistributes under `/usr/share/doc/orkeon/` (`LICENSE.md`, `THIRD-PARTY-NOTICES.md`); the .NET runtime is the base image's, which carries its own. The image exposes no port and declares no `HEALTHCHECK`: the daemon's HTTP surfaces, the A2A server and the [host API](../reference/host-api.md), are off by default. With `Orkeon:Host:Api:Enabled`, a `HEALTHCHECK` on `/healthz` and the orchestrator's readiness probe on `/readyz` are what the API is for (liveness never depends on the LLM; the page says what readiness checks). To expose crews from a container, set `Orkeon:Host:A2A:Host` to `http://+` — the loopback of a container is unreachable from outside it, so `A2A:Security` must declare an authentication scheme — and publish the port (`-p 5002:5002`).

---

## 7. What ships, and what does not

**Ships**: the host and its lifetime, the crew registry with per-run isolation and a concurrency ceiling, the gateway ports, the allow-list authorizer, thread-is-run routing, the throttled responder, the Discord channel with registered `/status`, `/stop`, `/files`, `/get` and `/put` slash commands and the stop button — one authorized path for all three —, the Microsoft Teams channel, with files in the personal chat, the Telegram channel (long polling or webhook, with registered commands, the stop button and files), and the opt-in A2A server, one skill per exposed crew.

**Does not ship**, and is not implied anywhere: a scheduler, hot configuration reload, adding or removing hosted crews while the daemon runs, every chat channel other than Discord, Teams and Telegram, and any HTTP surface beyond the Teams endpoint, the Telegram webhook, the A2A server and the [host API](../reference/host-api.md) (off by default: health probes, the run routes and `POST /runs/{id}/input`) — no A2A task records (`GET /a2a/tasks/{id}` answers `501`). One runner feature stays out of the daemon too: the `semantic_search` tool is not registered (the MCP servers of the `MCP` section are connected at startup, like a run's — see [MCP integration](mcp.md)). The gateway ports are shaped so the run event bus's JSONL protocol is a legitimate implementation of the same contract — the model is not closed around chat — but that channel is not written.

**One thing cannot be verified in CI**: the specification's own acceptance criterion — launching a crew from a real Discord thread, watching it progress, stopping it by button, with the service running as a systemd daemon. It needs a Discord account and a server, which is an owner action. The Teams channel is in the same place: it has been tried against recorded shapes and generated keys, never against a real tenant. So is the Telegram channel: its tests run against a hand-written fake of the Bot API, and the one that calls a real bot is skipped unless `ORKEON_TELEGRAM_TEST_TOKEN` is set. What CI does hold is everything either side of the socket: the message translation, the platforms' limits, authorization, routing, throttling and isolation.

---

## 8. In-process, or under `orkeon-host`

A .NET application can run a crew inside its own process: the `Orkeon.Scripting` package's
`ICrewScriptRunner` ([Hosting — running a crew in-process](../reference/hosting.md#running-a-crew-in-process))
builds the runner host of `orkeon run` for one run, returns the crew's output and disposes it.
That covers a crew the application calls and waits for: a request handler, a batch job, a test.
Its relative paths — the crew, the settings file, the mounts — resolve against the process working
directory, as for `orkeon run`; a cancelled run throws `OperationCanceledException`.

A crew needs `orkeon-host` instead when it must outlive a call:

- **It answers a chat channel.** The gateway, its allow-list, thread-is-run routing, the
  throttled responder and the `/status` / `/stop` commands live in the daemon only.
- **Other agents call it.** The A2A server, its agent card and its authentication are the
  daemon's.
- **Several crews share one service.** The crew registry, its concurrency ceiling, per-crew mount
  namespaces and per-run isolation are what `orkeon-host` adds over a single run.
- **It is supervised as a service.** systemd, a Windows service or the container image restart
  and log the daemon; an in-process run lives and dies with its caller.

A procedural `.ork.ts` — one that drives agents itself instead of handing a crew off through
`globalThis.crew` — is neither: it runs with `orkeon run`.

---

## 9. See also

- [The run event bus](run-event-bus.md) — the protocol a watching process reads, and the shape the gateway's ports were written to accommodate.
- [EventHub and crew lifecycle](event-hub-and-crew-lifecycle.md) — inter-crew messaging and its ACL.
- [Publication matrix](../reference/publication-matrix.md) — where `orkeon-host` ships.
