# The host API and the health probes

`orkeon-host` can serve a small HTTP API on a listener of its own: two health probes for systemd, Docker and Kubernetes, and the routes to start a hosted crew, follow it and stop it. It is **off by default**: a daemon must not open a port nobody asked for. (The A2A server is a separate listener, switched on separately — see [the service host](../architecture/service-host.md#5-other-agents-a2a).)

```json
{
  "Orkeon": {
    "Host": {
      "Api": {
        "Enabled": true,
        "Prefix": "http://localhost:5190/",
        "Security": { "AllowedAuthSchemes": ["ApiKey"], "ApiKeySecretNames": ["ORKEON_HOST_API_KEY"] },
        "ReadinessTags": [],
        "IdempotencyTtl": "24:00:00",
        "IdempotencyMaxKeys": 10000
      }
    }
  }
}
```

| Key | Default | Meaning |
|---|---|---|
| `Enabled` | `false` | Serves the API. Off, the host listens on no port for it. |
| `Prefix` | `http://localhost:5190/` | The listener prefix: scheme, host, port and a closing slash. `http://+:5190/` listens on every interface. |
| `Security` | none | What a caller presents on every route but the two probes: `AllowedAuthSchemes` (`Bearer`, `ApiKey`), `ApiKeySecretNames`, `RequireMutualTls`, `TrustedCertificateAuthorities`, `TrustedClientCertificateThumbprints` — the rules of A2A's `A2A:Security`, enforced by the same code (`HttpRequestAuthenticator`). `ApiKey` reads its keys through the secret provider (`ORKEON_<NAME>`), on every request. `Bearer` needs a validator: `A2A:Security:AzureAD` or `A2A:Security:Oidc`, or an `IAuthenticationProvider` the host registers. |
| `ReadinessTags` | `[]` | Health-check tags added to readiness. `llm` adds the LLM provider check (see below). |
| `SseKeepAliveInterval` | `00:00:15` | How long a quiet event stream waits before it writes a keep-alive frame. |
| `ReadinessCacheTtl` | `00:00:03` | How long a `/readyz` answer is reused before the checks run again (`00:00:00`: every request runs them). |
| `MaxEventStreams` | `64` | The most event streams (per-run and `GET /events`) served at once; the next one is refused with `503 too_many_streams` and a `Retry-After`. |
| `IdempotencyTtl` | `24:00:00` | How long an idempotency key is remembered. |
| `IdempotencyMaxKeys` | `10000` | The most keys held in memory. |
| `ResumeOnAnswer` | `false` | Attempts the resume of a suspended run when `POST /runs/{id}/input` records its answer. See [`POST /runs/{id}/resume`](#post-runsidresume). |
| `Cors:AllowedOrigins` | `[]` | The browser origins allowed to call the API (exact origins). Empty: CORS is off. See [Browser clients](#browser-clients). |
| `Cors:AllowPrivateNetwork` | `false` | Answers a Private Network Access preflight (`Access-Control-Request-Private-Network`) with `Access-Control-Allow-Private-Network: true`. |

A prefix beyond the loopback (`http://+:…`) with no authentication scheme and no `RequireMutualTls` is **refused at start** (exit 78): it would run crews for whoever can route to it. So are a prefix without its closing slash, a `Bearer` scheme without a validator, `RequireMutualTls` without a trust anchor, and a port another process holds. Under Windows the listener is HTTP.sys: a prefix other than the loopback needs a URL reservation for the service's account (`netsh http add urlacl url=http://+:5190/ user=<account>`); without it the start is refused with the same exit code and the hint.

**Without an `ApiKey` or `Bearer` scheme** (the loopback default, no key needed, and also `RequireMutualTls` alone: a browser presents an installed client certificate on its own) the API still refuses what a web page opened in the operator's browser could send: a `POST` whose `Content-Type` is not `application/json` answers `415 unsupported_media_type` (a cross-site form cannot set it), and a request whose `Host` header is not the listener's own (`localhost`, `127.0.0.1`, `[::1]` on the configured port) answers `421 misdirected_request` (DNS rebinding). Send `Content-Type: application/json` on every `POST`, `/runs/{id}/cancel` included. With an `ApiKey` or `Bearer` scheme configured, these two checks are not made: a page cannot set the header. The daemon's [A2A listener](../architecture/service-host.md#5-other-agents-a2a) makes the same two checks under the same condition.

## Browser clients

A web page or a mobile web app can call the API from another origin once `Orkeon:Host:Api:Cors` lists that origin. CORS is **closed by default**: with `AllowedOrigins` empty or the section absent, no `Access-Control-*` header is written and `OPTIONS` is not handled.

```json
{
  "Orkeon": {
    "Host": {
      "Api": {
        "Security": { "AllowedAuthSchemes": ["ApiKey"], "ApiKeySecretNames": ["ORKEON_HOST_API_KEY"] },
        "Cors": { "AllowedOrigins": ["https://mobile.example.org"] }
      }
    }
  }
}
```

- **Origins.** Each entry is an exact origin: scheme `http` or `https`, host, optional port; no path, no trailing slash, no query, no user info. Scheme and host compare case-insensitively, the port numerically (`https://x.org:443` equals `https://x.org`); never a prefix, suffix or wildcard match. The response echoes the configured origin in its serialised form (lowercase scheme and host, default port left out), never the request's raw value.
- **Refused at start** (exit 78, the message names `Orkeon:Host:Api:Cors:AllowedOrigins`): an entry that is not an origin; `*`; CORS configured without an `ApiKey` or `Bearer` scheme in `Security:AllowedAuthSchemes`. `RequireMutualTls` alone does not lift the last one: a browser presents an installed client certificate on its own, and without a header credential the API relies on the browser guard above so that no page can drive it.
- **Preflight.** `OPTIONS` on any path carrying `Origin` and `Access-Control-Request-Method` answers `204` without authentication; it starts nothing and reads nothing. For an allowed origin: `Access-Control-Allow-Origin: <origin>`, `Access-Control-Allow-Methods: GET, POST`, `Access-Control-Allow-Headers: Authorization, Content-Type, Last-Event-ID, Accept`, `Access-Control-Max-Age: 600`, `Vary: Origin`. With `AllowPrivateNetwork: true` and the request header `Access-Control-Request-Private-Network: true`, also `Access-Control-Allow-Private-Network: true` (Private Network Access: a page on the internet calling a host on a private address). Any other origin: `204` with `Vary: Origin` and no `Access-Control-*` header, so the browser blocks the call.
- **Actual requests.** From an allowed origin, every response carries `Access-Control-Allow-Origin`, `Access-Control-Expose-Headers: Retry-After` and `Vary: Origin`: errors including `401` and `403`, the probes `/healthz` and `/readyz`, and the event streams `GET /runs/{id}/events` and `GET /events` (SSE and NDJSON). Another `Origin` gets only `Vary: Origin`. A request without `Origin` (curl, a native client) is unchanged.
- **No credentials mode.** `Access-Control-Allow-Credentials` is never written: the API authenticates by the `Authorization` header, never a cookie.
- **The event stream.** The browser's `EventSource` cannot set an `Authorization` header, and the API takes no credential in the query string. A page reads the stream with `fetch` and a stream reader (SSE or NDJSON) and sends `Last-Event-ID` itself when it reconnects.
- **Mixed content.** The API has no TLS front of its own: a page served over https cannot call an http API (loopback excepted). A remote browser client still needs a TLS reverse proxy, but no longer on the same origin as the page.
- **A2A.** The [A2A listener](../architecture/service-host.md#5-other-agents-a2a) shares the authenticator and the browser guard but is not a browser API: it writes no CORS header.

## Probes

Both answer without authentication — an orchestrator holds no credential — and with a JSON body `{ "status", "checks": [ { "name", "status" } ] }`. A failed check's exception goes to the log, never to the body.

### `GET /healthz` — liveness

Runs the checks tagged `live`: **`system_resources`** (process memory against `Telemetry:MaxMemoryMB`; over it, `degraded`, which still answers 200). It reads the process and nothing else: **liveness never depends on the LLM, the state store, the run history or any other service**, so a provider outage never makes an orchestrator restart a daemon that is fine. `200`, also while the host stops (with `"status": "stopping"`, see below): a draining process is alive, and a liveness `503` would have an orchestrator kill it before its runs finish. `503` only when a `live` check is unhealthy.

### `GET /readyz` — readiness

Runs the checks tagged `ready`, plus those whose tag `ReadinessTags` lists. `200` when none is unhealthy, `503` otherwise.

| Check | What it verifies | Reaches |
|---|---|---|
| `crew_registry` | At least one crew is hosted and the host still admits runs. | memory |
| `state_store` | The checkpoint store answers a read (`IStateStore`). Healthy when none is registered. | the store |
| `run_history` | The run history answers a query (`IRunHistoryReader`). Healthy when the history is off. | the history |
| `memory_provider` | The memory provider answers (`IMemoryProvider`). | the provider |
| `llm_provider` | **Only when `ReadinessTags` contains `llm`.** The LLM provider answers. | the model service |

The LLM check is out of readiness by default: a provider's outage takes every run down but not the daemon, and an orchestrator that pulled the host out of rotation would turn a partial failure into a total one. Add `"llm"` to `ReadinessTags` when a load balancer should route away from a host that cannot reach its model.

**While the host stops**, from the moment admission closes — the whole `ShutdownGracePeriod` — both probes report `"status": "stopping"`: `/readyz` answers `503`, so a load balancer stops sending traffic while the runs in flight finish, and `/healthz` keeps answering `200`, so a liveness probe never restarts the process mid-drain.

```bash
curl -s localhost:5190/healthz
curl -s -o /dev/null -w '%{http_code}\n' localhost:5190/readyz
```

systemd has no HTTP probe: use `ExecStartPost` to wait for readiness if a script needs it (`curl --retry 10 --retry-connrefused -f localhost:5190/readyz`), and leave `Type=notify` as the unit's own readiness. Docker and Kubernetes:

```dockerfile
HEALTHCHECK --interval=30s --timeout=3s CMD curl -fs http://localhost:5190/healthz || exit 1
```

```yaml
livenessProbe:  { httpGet: { path: /healthz, port: 5190 } }
readinessProbe: { httpGet: { path: /readyz,  port: 5190 } }
```

(the container's prefix is `http://+:5190/`, with an authentication scheme; the probes stay open.)

## Runs

Every route below needs the credentials of `Security`. Bodies and answers are JSON, with snake_case names; an error is `{ "error": "<code>", "message": "…" }`.

### One id end to end

The id of a run is the one the daemon mints when it admits the run (a ULID, an `ExecutionId`). It is the run's identity everywhere: the `run_id` of this API, the A2A task's run, `orkeon runs` and the run history, the checkpoint session (`--resume`), the `correlationId` of every event. `run.started` repeats it as `hostRunId`.

### `POST /runs`

```json
{ "crew": "support", "prompt": "What changed?", "variables": { "topic": "elections" }, "idempotency_key": "order-8841" }
```

`crew` and `prompt` are required; `variables` holds strings only; unknown fields are refused. The body is capped at 1 MiB.

| Answer | When |
|---|---|
| `202 { "run_id", "idempotent_replay": false }` | The run was admitted; it goes on in the background. |
| `200 { "run_id", "idempotent_replay": true }` | The `idempotency_key` had been seen with the same request: the first request's run. |
| `409 idempotency_conflict` | The key had been seen with a different request. |
| `400 invalid_request` | A malformed body. `413 payload_too_large` when it is larger than 1 MiB. |
| `404 unknown_crew` | No hosted crew by that name. |
| `429 at_limit` + `Retry-After: 5` | The crew is at its `MaxConcurrentRuns`. |
| `503 host_stopping` | The host is stopping: nothing starts. |

### `GET /runs`, `GET /runs/{id}`, `POST /runs/{id}/cancel`

`GET /runs?crew=&status=&limit=` lists the recorded runs, newest first, as `200 { "runs": [ … ] }`, each entry the object `GET /runs/{id}` reads without `pending_input` (`crew` is resolved to the hosted name ignoring case; a name no hosted crew has is used as given, as it may be a crew key of another process writing the same history, and gives an empty list when nothing matches; `limit` is clamped to 1–500, 50 when absent or not a number; `status` is one of `running`, `succeeded`, `failed`, `orphaned`, `waiting_for_input`, anything else answers `400 invalid_request`; the filter applies before `limit`, so you get the `limit` newest runs in that status; `orphaned` is the status as read, so `status=running` does not list a killed run); `GET /runs/{id}` reads one: `run_id`, `crew`, `status` (`running`, `succeeded`, `failed`, `orphaned`, `waiting_for_input`), `started_at`, `finished_at`, `error`, and `pending_input` (`request_id`, `kind` — `text`, `confirm`, `choice`, `multi_choice` or `tool_approval` —, `prompt`, `choices?`) while the run holds or stopped on a question. `POST /runs/{id}/cancel` answers `202` and stops a running run (the run then reads `failed`: its `run.finished` carries exit code 130), `409 run_not_running` for a run that is over, `404 unknown_run` for an id nobody knows. A `required` crew refused because the decision circuit is off ends on a `run.finished` with exit code 69. The reading routes read the run history: with `Orkeon:RunHistory:Enabled` off, `GET /runs` and `GET /runs/{id}/events` answer `501 run_history_disabled`, and `GET /runs/{id}` still reads a run in flight in this process (`running`) and answers `501` for any other id (the daemon enables the history by default).

### `POST /runs/{id}/input`

Answers the question a run waits on (needs `Orkeon:Checkpointing:Enabled`). Body: `{"request_id": "...", "answer": "..."}`; `request_id` is optional (the question the run waits on; for a suspended run, the question it stopped on, the one its exit showed). `answer` is the text (a confirmation is `yes` or `no`, several choices a JSON array, a tool approval `allow`, `allow_for_session` or `deny`). A `human_input` `form` is one durable question per question of the form, each with its own `request_id`, answered in turn; under `Orkeon:HumanInput:Pause: Suspend` the run suspends once per question, and a resume does not ask again the questions already answered. The run that holds on the question in this process goes on: `200 {"status": "delivered"}`. A run that was suspended (the hold timeout, `Orkeon:HumanInput:Pause: Suspend`) has the answer recorded: `202 {"status": "recorded"}`, and the run is resumed with [`POST /runs/{id}/resume`](#post-runsidresume) (a run the API started) or `orkeon run <crew> --resume <id>`; the daemon does not resume a run by itself unless `Orkeon:Host:Api:ResumeOnAnswer` is on (see [`POST /runs/{id}/resume`](#post-runsidresume)). The same answer given again before the resume (a retried POST) is the same fact: `200 {"status": "already_answered"}`. A different answer, or any answer once the question is closed: `409 no_pending_input`, `409 request_mismatch` for another question than the one asked, `409 request_id_required` (the message lists the held ids) when the run holds several questions at once and the body names none, `400 invalid_request` without an answer, `413 payload_too_large` for a body over 1 MiB, `404` for an unknown run, `409 input_unavailable` when the host keeps no checkpoints. The route goes through the same authorization as the other `/runs` routes. `Orkeon:HumanInput:Pause` is `Hold` by default in the daemon, with a `HoldTimeout` of 30 minutes (counted from the question; `RunTimeout` does not run while the run holds, so the hold expiry, which suspends the run, is what ends the wait); the run's history shows `input.needed` (with `requestId`) and `input.given`, and a suspended run ends `run.finished` `status: waiting_for_input`, `exitCode: 75`.

### `POST /runs/{id}/resume`

Resumes a suspended run (needs `Orkeon:Checkpointing:Enabled` and the run history). No body (`Content-Type: application/json` like any POST). `202 {"run_id": "<id>", "status": "running"}` once the resume is admitted, its checkpoint session found and the run's folders reopened (a failure to reopen the folders answers like any failed start). The run keeps its id and its events continue in the same history: a second `run.started` (with `resumed: true`, also shown on [`GET /events`](#get-events)), then the rest, `seq` increasing across the resume, so `GET /runs/{id}/events` with `Last-Event-ID` simply continues, and `GET /runs/{id}` reads `running` again until the resumed run ends.

Only a run started by `POST /runs` that ended `waiting_for_input` is resumed, and only one this daemon recorded (its `run.started` names a hosted crew and carries `hostRunId`) whose checkpoint session exists under the key the crew loads from its configured path. The checkpoint does not hold the prompt and the variables (only a fingerprint of each task as the input filled it), so the daemon resumes with the input recorded at the first start: `run.started` of a hosted run records its `origin` (`api`, a chat channel, `a2a`) and, for an API run only, its `input` (`prompt`, `variables`) and `inputKept`, whether the history kept the input unmasked. The input goes through the history's masking like every payload: if the masking changed it (a variable named like a credential, a value that looks like a secret), the run cannot be resumed through the API.

The resumed run is admitted by the registry under its existing id: it counts in `MaxConcurrentRuns`, can be cancelled with `POST /runs/{id}/cancel`, is drained at shutdown, and runs under `RunTimeout` and in the crew's own mount namespace (`HostedCrewOptions.Mounts`) like a first run; the run's folders, kept when it ended waiting (the retention age does not sweep an API run's folders while it waits for input), are reopened. Before anything is recorded the daemon loads the crew in a scope of its own to compute the key, so a refused resume leaves the run's history untouched. What a resume replays is unchanged: the task that asked runs again from its start, a question left unanswered is asked again (and the run holds again in the daemon), the fallback recorded for an unanswered form is read back as an answer (#519); the answers of a form already recorded are not asked again. The route goes through the same authorization as the other `/runs` routes.

**Resuming on the answer (`Orkeon:Host:Api:ResumeOnAnswer`, `false` by default).** Off, nothing above changes. On, when `POST /runs/{id}/input` records an answer (the `202 recorded` case only), the daemon attempts the resume this route would make and answers `202 {"run_id": "<id>", "request_id": "<id>", "status": "resuming"}` once the resume is admitted: the run is then exactly a run resumed by the route (same id, a second `run.started` with `resumed: true`, `seq` continuing). When the resume is refused, the answer stays recorded and the status stays `202`: `{"run_id": "<id>", "request_id": "<id>", "status": "recorded", "resume": {"error": "<code>", "message": "...", "retry_after": <seconds>}}`, the run still waits, answered, and the client resumes it later with this route. `resume.error` is any code this route answers for that run at that instant (`input_required` when the answer was for another question than the one the run stopped on, `run_not_resumable`, `unknown_crew`, `at_limit`, `host_stopping`, `resume_check_timed_out`, `run_history_disabled`, `unknown_run`, `run_not_suspended` when the run is in flight or was already resumed by another request, and `internal_error`, also used when the resume attempt itself failed: the host log has the details); `retry_after` is present only when the route would send `Retry-After`. An answer given just as the run suspends, while it still releases its slot, makes the daemon wait and try again by itself for about ten seconds before it reports `run_settling` (with `retry_after`). The same answer posted again while the run still waits attempts the resume again: `202 resuming` once admitted, else `200 {"status": "already_answered", "resume": {...}}`, so a client retries a refused resume (`at_limit`) with the request it already made, or with this route. Only one resume is ever admitted for a run: a second attempt while the first is in flight reads `run_not_suspended`. `200 delivered` (a run holding the question in this process) starts nothing. A client that lost the `resuming` response and posts the same answer again gets `409 no_pending_input` once the resumed run has started (the question is closed): it reads `GET /runs/{id}`. A request the host's stop cancels during the attempt gets no response, like any request in flight then; its answer is recorded. A client that retries names `request_id`: an answer without one goes to the question the run waits on at that instant, which after a resume may be its next one. A form under `Orkeon:HumanInput:Pause: Suspend` is resumed once per answered question, and each resume runs the asking task again from its start, as with the route. The attempt is made after the answer is recorded and holds no other answer back; `/input` answers once the resume is admitted or refused. The setting needs what this route needs (checkpointing, the run history); a chat or A2A run is still not resumable through the API.

| Answer | When |
|---|---|
| `409 input_unavailable` | the host keeps no checkpoints (`Orkeon:Checkpointing:Enabled` off), as for `/input` |
| `501 run_history_disabled` | the run history is off: the daemon reads the run's crew, origin and input there |
| `404 unknown_run` | no such run |
| `409 run_not_suspended` | the run is running (a second resume while the first is in flight included), or ended otherwise than `waiting_for_input`, or its session is completed |
| `409 run_not_resumable` | not recorded by this daemon (no `hostRunId`), not started by the API (a chat channel, A2A, or a run recorded before the host kept the origin), input not kept unmasked, no checkpoint session under the crew's current key (its name inside the definition or its path changed), or the crew no longer loads, or the run's kept folders are missing |
| `404 unknown_crew` | the run's crew is no longer hosted by this daemon |
| `409 input_required` | the question the run stopped on has no recorded answer yet; the message names its `request_id` |
| `409 run_settling` + `Retry-After: 1` | the run has suspended (its history reads `waiting_for_input`) but is still settling in the registry, just after `run.finished`; retry |
| `429 at_limit` + `Retry-After` | the crew is at `MaxConcurrentRuns` |
| `503 resume_check_timed_out` + `Retry-After` | the resume check outlived the run deadline; the run is still suspended, retry |
| `503 host_stopping` | the host is stopping |

### `GET /runs/{id}/events`

The run's events, from the history, then live until `run.finished`. With `Accept: text/event-stream` it is SSE: `id: <seq>`, `event: <kind>`, `data: <the event, in the wire form of the run event bus>`. Otherwise it is NDJSON (`application/x-ndjson`), one event per line. `?from=<seq>` starts at that seq (inclusive); the `Last-Event-ID` header, which an SSE client sends when it reconnects, resumes **after** the seq it names and wins over `from`. `seq` increases strictly within a run, across a `--resume` too. While a run is quiet the stream writes a keep-alive frame every `SseKeepAliveInterval` (an SSE comment `: keep-alive`, a blank line in NDJSON): the write is what notices a client that went away, so an abandoned stream ends instead of living as long as the run. A client that disconnects ends its stream quietly (logged at Debug). Beyond `MaxEventStreams` streams at once, the answer is `503 too_many_streams`.

### `GET /crews`

Lists the crews the host serves, so a client can offer the names `POST /runs` and `GET /runs?crew=` take.

```json
{ "crews": [ { "name": "support", "description": "Answers support questions", "max_concurrent_runs": 4, "running": 1 } ] }
```

- `name`: the crew name `POST /runs` and `GET /runs?crew=` take.
- `description`: `Orkeon:Host:Crews[].Description` from the configuration, absent when none is configured. It is never read from the crew definition: the route loads no crew.
- `max_concurrent_runs`: the crew's `Profile.MaxConcurrentRuns`.
- `running`: the runs of that crew in flight in this process, whatever started them (API, chat channel, A2A). It is the count the admission compares with the limit: `running == max_concurrent_runs` means the next `POST /runs` answers `429 at_limit`.
- Order: the order of `Orkeon:Host:Crews`. `Path` and `Mounts` are never exposed (they are physical server paths).

The route has the same authentication as the `/runs` routes (`401` without a credential when a scheme is configured), and the browser guard (`421`, `415`) applies as on every route. It does not read the run history: it works with `Orkeon:RunHistory:Enabled` off (no `501`) and while the host stops. Any other method on `/crews`, and any `/crews/{name}`, answers `405 method_not_allowed`. An unknown path still answers `404` without a credential.

### `GET /events`

One stream for the whole host: the run-status events of every run this daemon runs, so a client that watches many runs holds one connection instead of one per run. It carries only `run.started`, `run.finished`, `input.needed` and `input.given`; task, tool, LLM and cost events stay on `GET /runs/{id}/events`. The format is the per-run stream's: with `Accept: text/event-stream` it is SSE (`event: <kind>`, `data: <json>`, and **no** `id:` line), otherwise NDJSON (`application/x-ndjson`), one JSON object per line. The same keep-alive frame is written every `SseKeepAliveInterval` (`: keep-alive` in SSE, an empty line in NDJSON), and a first one as soon as the client connects: it sends the response headers, and a client that has them is subscribed. Unlike a run's stream it does not end with a run: it lives until the client leaves (which ends it quietly) or the host stops.

Each frame is `{"run_id": "...", "crew": "support", "event": { ... }}`, where `event` is the wire form of the run event as on the per-run stream (`v`, `seq`, `ts`, `kind`, `crewId`, `agentId`, `correlationId`, `causationId`, then the properties of the payload), with one difference: this is a status stream, so its copy of `run.started` carries only `target`, `crewKey`, `hostRunId`, `origin` and `resumed` (when true) in its payload. The caller's input (`input`, `inputKept`) and `idempotencyKey`, `requestHash` are not on it; the history and `GET /runs/{id}/events` keep the whole event. The payload goes through the same redaction as the history. A frame's `seq` is the one the history stores for that event: a resumed run emits on this stream a second `run.started` with `resumed: true`, then its `run.finished`, and its frames continue the first half's `seq`, as the history and `GET /runs/{id}/events` do. With the run history off, `seq` is the run's own count from 1 (the API resumes no run without the history, so a run id never restarts its count in that process). `?crew=<hosted name>` narrows the stream to one hosted crew; it is matched ignoring case and resolved to the hosted name, as `GET /crews` and `POST /runs` do, and a name no hosted crew has answers `404 unknown_crew`.

- **Source.** An in-process observer that the daemon's own runs publish to: the runs started by `POST /runs`, the chat channels, A2A and the like. A run another process records in the same history (`orkeon run`) never appears on it. It reads the history only to number a resumed run's frames, so it works with `Orkeon:RunHistory:Enabled` off.
- **Authorization.** As the `/runs` routes: behind the authenticator (`401` without the credential when a scheme is configured), and the browser guard applies. Any other method on `/events`, and any `/events/{x}`, answers `405 method_not_allowed`.
- **Cap.** It shares the `MaxEventStreams` budget with the per-run streams; beyond it the answer is `503 too_many_streams` with a `Retry-After`.
- **Live only.** There is no replay and no `Last-Event-ID` or cursor (`seq` is per run). A client that was disconnected reconciles from the reading routes. After it connects, or reconnects: **open the stream first**, then read `GET /runs?status=running` and `GET /runs?status=waiting_for_input` (and `GET /runs/{id}` for a `pending_input`) to catch up on what changed while it was away. Opening the stream before reading lets nothing fall between the two.
- **A slow client.** Each stream has a bounded buffer of 1024 frames. A stream that falls that far behind is ended by the host, which closes the connection at once (a client that stopped reading without closing does not keep its `MaxEventStreams` slot): the client reconnects and reconciles as above.
- **`orphaned`.** A run found `orphaned` (its process gone without a `run.finished`) is never announced on the stream: `orphaned` is seen on `GET /runs` only.

## Idempotency

`idempotency_key` (1 to 255 characters) makes `POST /runs` safe to replay.

- **What is compared.** The key, and a SHA-256 of the request (the crew as the host names it, the prompt, the variables sorted by name). Same key and same hash: the first run's id, `200`. Same key, another hash: `409`.
- **Concurrency.** Two requests with the same key that arrive at once start **one** run: the first reserves the key under a lock before it starts anything, the second waits for that start and answers with the first's run id. A refused attempt (`429`, `503`, `404`) releases the key, so the client may retry it.
- **Where keys live.** In memory, for `IdempotencyTtl` (24 hours by default, counted from the run's start), at most `IdempotencyMaxKeys` — the oldest finished ones go first. The key and the hash are also written into the `run.started` event of the run, in the run history.
- **Across a restart.** When the API starts, the keys of the runs the history holds from the last `IdempotencyTtl` (newest 1000) are read back, so a replay after a restart still answers `200` on the same run. This lasts as long as the history keeps the run (`Orkeon:RunHistory` retention) and the TTL has not passed. **With the history off, a restart forgets every key**, and a replay starts a new run. A history that cannot be read at start costs the keys of before the restart, not the start; a warning says so.
- A run sent without a key is never deduplicated.

## Not in this API

Resuming on the answer itself is off by default: `/input` answers `202 {"status": "recorded"}` for a suspended run, and the resume is a second, explicit request (`POST /runs/{id}/resume`); resuming on the answer is a setting (`Orkeon:Host:Api:ResumeOnAnswer`, off by default), and with it off the daemon never resumes a run by itself. A chat or A2A run is not resumable through the API: `orkeon run <crew file> --resume <id>` resumes it, with no conversation. Streaming the run's LLM tokens is not either: the events carry the task and tool progress the event bus publishes.
