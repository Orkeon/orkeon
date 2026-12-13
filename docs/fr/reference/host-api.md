# L'API du host et les sondes de santé

`orkeon-host` peut servir une petite API HTTP sur un listener à lui : deux sondes de santé pour systemd, Docker et Kubernetes, et les routes pour lancer une crew hébergée, la suivre et l'arrêter. Elle est **désactivée par défaut** : un daemon ne doit pas ouvrir un port que personne n'a demandé. (Le serveur A2A est un autre listener, activé à part — voir [le host de service](../architecture/service-host.md).)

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

| Clé | Défaut | Sens |
|---|---|---|
| `Enabled` | `false` | Sert l'API. Désactivée, le host n'écoute aucun port pour elle. |
| `Prefix` | `http://localhost:5190/` | Le préfixe du listener : schéma, hôte, port et une barre oblique finale. `http://+:5190/` écoute sur toutes les interfaces. |
| `Security` | aucune | Ce qu'un appelant présente sur toute route sauf les deux sondes : `AllowedAuthSchemes` (`Bearer`, `ApiKey`), `ApiKeySecretNames`, `RequireMutualTls`, `TrustedCertificateAuthorities`, `TrustedClientCertificateThumbprints` — les règles de `A2A:Security`, appliquées par le même code (`HttpRequestAuthenticator`). `ApiKey` lit ses clés par le fournisseur de secrets (`ORKEON_<NOM>`), à chaque requête. `Bearer` demande un validateur : `A2A:Security:AzureAD` ou `A2A:Security:Oidc`, ou un `IAuthenticationProvider` que le host enregistre. |
| `ReadinessTags` | `[]` | Tags de health checks ajoutés à la disponibilité. `llm` ajoute le contrôle du fournisseur LLM (voir plus bas). |
| `SseKeepAliveInterval` | `00:00:15` | Combien de temps un flux d'événements silencieux attend avant d'écrire une trame de maintien. |
| `ReadinessCacheTtl` | `00:00:03` | Combien de temps une réponse de `/readyz` est réutilisée avant que les contrôles ne tournent de nouveau (`00:00:00` : chaque requête les lance). |
| `MaxEventStreams` | `64` | Le plus de flux d'événements (par run et `GET /events`) servis à la fois ; le suivant est refusé par `503 too_many_streams` et un `Retry-After`. |
| `IdempotencyTtl` | `24:00:00` | Combien de temps une clé d'idempotence est retenue. |
| `IdempotencyMaxKeys` | `10000` | Le plus de clés tenues en mémoire. |
| `ResumeOnAnswer` | `false` | Tente la reprise d'un run suspendu quand `POST /runs/{id}/input` enregistre sa réponse. Voir [`POST /runs/{id}/resume`](#post-runsidresume). |
| `Cors:AllowedOrigins` | `[]` | Les origines navigateur autorisées à appeler l'API (origines exactes). Vide : le CORS est désactivé. Voir [Clients navigateur](#clients-navigateur). |
| `Cors:AllowPrivateNetwork` | `false` | Répond à un preflight Private Network Access (`Access-Control-Request-Private-Network`) par `Access-Control-Allow-Private-Network: true`. |

Un préfixe au-delà de la boucle locale (`http://+:…`) sans schéma d'authentification ni `RequireMutualTls` est **refusé au démarrage** (code 78) : il lancerait des crews pour quiconque peut le joindre. Le sont aussi un préfixe sans barre oblique finale, un schéma `Bearer` sans validateur, `RequireMutualTls` sans ancre de confiance et un port qu'un autre processus tient. Sous Windows le listener est HTTP.sys : un préfixe autre que la boucle locale demande une réservation d'URL pour le compte du service (`netsh http add urlacl url=http://+:5190/ user=<compte>`) ; sans elle le démarrage est refusé, avec le même code et l'indication.

**Sans schéma `ApiKey` ni `Bearer`** (le défaut sur la boucle locale, aucune clé requise, et aussi `RequireMutualTls` seul : un navigateur présente de lui-même un certificat client installé) l'API refuse tout de même ce que pourrait envoyer une page web ouverte dans le navigateur de l'opérateur : un `POST` dont le `Content-Type` n'est pas `application/json` reçoit `415 unsupported_media_type` (un formulaire inter-sites ne peut pas le fixer), et une requête dont l'en-tête `Host` n'est pas celui du listener (`localhost`, `127.0.0.1`, `[::1]` sur le port configuré) reçoit `421 misdirected_request` (rebond DNS). Envoyez `Content-Type: application/json` sur chaque `POST`, `/runs/{id}/cancel` compris. Avec un schéma `ApiKey` ou `Bearer` configuré, ces deux contrôles ne sont pas faits : une page ne peut pas fixer l'en-tête. Le [listener A2A](../architecture/service-host.md#5-autres-agents-a2a) du démon fait les deux mêmes contrôles dans les mêmes conditions.

## Clients navigateur

Une page web ou une application web mobile peut appeler l'API depuis une autre origine dès que `Orkeon:Host:Api:Cors` liste cette origine. Le CORS est **fermé par défaut** : avec `AllowedOrigins` vide ou la section absente, aucun en-tête `Access-Control-*` n'est écrit et `OPTIONS` n'est pas traité.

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

- **Origines.** Chaque entrée est une origine exacte : schéma `http` ou `https`, hôte, port facultatif ; ni chemin, ni barre finale, ni requête, ni identifiants. Le schéma et l'hôte se comparent sans tenir compte de la casse, le port numériquement (`https://x.org:443` égale `https://x.org`) ; jamais de correspondance par préfixe, suffixe ou joker. La réponse renvoie l'origine configurée sous sa forme sérialisée (schéma et hôte en minuscules, port par défaut omis), jamais la valeur brute de la requête.
- **Refusé au démarrage** (code 78, le message nomme `Orkeon:Host:Api:Cors:AllowedOrigins`) : une entrée qui n'est pas une origine ; `*` ; le CORS configuré sans schéma `ApiKey` ou `Bearer` dans `Security:AllowedAuthSchemes`. `RequireMutualTls` seul ne lève pas le dernier : un navigateur présente de lui-même un certificat client installé, et sans identifiant en en-tête l'API compte sur la garde navigateur ci-dessus pour qu'aucune page ne puisse la piloter.
- **Preflight.** `OPTIONS` sur n'importe quel chemin portant `Origin` et `Access-Control-Request-Method` répond `204` sans authentification ; il ne démarre rien et ne lit rien. Pour une origine autorisée : `Access-Control-Allow-Origin: <origine>`, `Access-Control-Allow-Methods: GET, POST`, `Access-Control-Allow-Headers: Authorization, Content-Type, Last-Event-ID, Accept`, `Access-Control-Max-Age: 600`, `Vary: Origin`. Avec `AllowPrivateNetwork: true` et l'en-tête de requête `Access-Control-Request-Private-Network: true`, aussi `Access-Control-Allow-Private-Network: true` (Private Network Access : une page d'internet qui appelle un host sur une adresse privée). Toute autre origine : `204` avec `Vary: Origin` et aucun en-tête `Access-Control-*`, le navigateur bloque donc l'appel.
- **Requêtes réelles.** Depuis une origine autorisée, chaque réponse porte `Access-Control-Allow-Origin`, `Access-Control-Expose-Headers: Retry-After` et `Vary: Origin` : les erreurs dont `401` et `403`, les sondes `/healthz` et `/readyz`, et les flux d'événements `GET /runs/{id}/events` et `GET /events` (SSE et NDJSON). Une autre `Origin` ne reçoit que `Vary: Origin`. Une requête sans `Origin` (curl, client natif) est inchangée.
- **Pas de mode credentials.** `Access-Control-Allow-Credentials` n'est jamais écrit : l'API s'authentifie par l'en-tête `Authorization`, jamais par cookie.
- **Le flux d'événements.** L'`EventSource` du navigateur ne peut pas poser d'en-tête `Authorization`, et l'API n'accepte aucun identifiant dans la chaîne de requête. Une page lit le flux avec `fetch` et un lecteur de flux (SSE ou NDJSON) et envoie elle-même `Last-Event-ID` à la reconnexion.
- **Contenu mixte.** L'API n'a pas de façade TLS propre : une page servie en https ne peut pas appeler une API en http (boucle locale exceptée). Un client navigateur distant a toujours besoin d'un reverse proxy TLS, mais plus sur la même origine que la page.
- **A2A.** Le [listener A2A](../architecture/service-host.md#5-autres-agents-a2a) partage l'authentificateur et la garde navigateur mais n'est pas une API de navigateur : il n'écrit aucun en-tête CORS.

## Sondes

Les deux répondent sans authentification — un orchestrateur ne détient aucun identifiant — avec un corps JSON `{ "status", "checks": [ { "name", "status" } ] }`. L'exception d'un contrôle en échec va au journal, jamais au corps.

### `GET /healthz` — vivacité

Exécute les contrôles de tag `live` : **`system_resources`** (la mémoire du processus contre `Telemetry:MaxMemoryMB` ; au-delà, `degraded`, qui répond encore 200). Il lit le processus et rien d'autre : **la vivacité ne dépend jamais du LLM, du magasin d'état, de l'historique de runs ni d'aucun autre service**, si bien qu'une panne de fournisseur ne fait jamais redémarrer par un orchestrateur un daemon qui va bien. `200`, y compris pendant l'arrêt du host (avec `"status": "stopping"`, voir plus bas) : un processus qui se vide est vivant, et un `503` de vivacité le ferait tuer par un orchestrateur avant la fin de ses runs. `503` seulement quand un contrôle `live` est en échec.

### `GET /readyz` — disponibilité

Exécute les contrôles de tag `ready`, plus ceux dont `ReadinessTags` liste le tag. `200` quand aucun n'est en échec, `503` sinon.

| Contrôle | Ce qu'il vérifie | Atteint |
|---|---|---|
| `crew_registry` | Au moins une crew est hébergée et le host admet encore des runs. | la mémoire |
| `state_store` | Le magasin de checkpoints répond à une lecture (`IStateStore`). Sain quand aucun n'est enregistré. | le magasin |
| `run_history` | L'historique de runs répond à une requête (`IRunHistoryReader`). Sain quand l'historique est désactivé. | l'historique |
| `memory_provider` | Le fournisseur de mémoire répond (`IMemoryProvider`). | le fournisseur |
| `llm_provider` | **Seulement quand `ReadinessTags` contient `llm`.** Le fournisseur LLM répond. | le service du modèle |

Le contrôle du LLM est hors disponibilité par défaut : la panne d'un fournisseur fait tomber tous les runs mais pas le daemon, et un orchestrateur qui sortirait le host de la rotation transformerait une panne partielle en panne totale. Ajoutez `"llm"` à `ReadinessTags` quand un répartiteur de charge doit s'écarter d'un host qui ne joint pas son modèle.

**Pendant l'arrêt du host**, dès la fermeture de l'admission — toute la `ShutdownGracePeriod` —, les deux sondes indiquent `"status": "stopping"` : `/readyz` répond `503`, pour qu'un répartiteur cesse d'envoyer du trafic pendant que les runs en cours se terminent, et `/healthz` continue de répondre `200`, pour qu'une sonde de vivacité ne redémarre jamais le processus en plein arrêt.

```bash
curl -s localhost:5190/healthz
curl -s -o /dev/null -w '%{http_code}\n' localhost:5190/readyz
```

systemd n'a pas de sonde HTTP : utilisez `ExecStartPost` pour attendre la disponibilité si un script en a besoin (`curl --retry 10 --retry-connrefused -f localhost:5190/readyz`), et laissez `Type=notify` comme disponibilité propre de l'unité. Docker et Kubernetes :

```dockerfile
HEALTHCHECK --interval=30s --timeout=3s CMD curl -fs http://localhost:5190/healthz || exit 1
```

```yaml
livenessProbe:  { httpGet: { path: /healthz, port: 5190 } }
readinessProbe: { httpGet: { path: /readyz,  port: 5190 } }
```

(le préfixe du conteneur est `http://+:5190/`, avec un schéma d'authentification ; les sondes restent ouvertes.)

## Runs

Toute route ci-dessous demande les identifiants de `Security`. Les corps et réponses sont du JSON, aux noms en snake_case ; une erreur est `{ "error": "<code>", "message": "…" }`.

### Un seul id de bout en bout

L'id d'un run est celui que le daemon frappe quand il admet le run (une ULID, un `ExecutionId`). C'est l'identité du run partout : le `run_id` de cette API, le run d'une tâche A2A, `orkeon runs` et l'historique de runs, la session de checkpoint (`--resume`), le `correlationId` de chaque événement. `run.started` le répète sous `hostRunId`.

### `POST /runs`

```json
{ "crew": "support", "prompt": "What changed?", "variables": { "topic": "elections" }, "idempotency_key": "order-8841" }
```

`crew` et `prompt` sont obligatoires ; `variables` ne contient que des chaînes ; un champ inconnu est refusé. Le corps est plafonné à 1 Mio.

| Réponse | Quand |
|---|---|
| `202 { "run_id", "idempotent_replay": false }` | Le run est admis ; il continue en arrière-plan. |
| `200 { "run_id", "idempotent_replay": true }` | L'`idempotency_key` avait été vue avec la même requête : le run de la première. |
| `409 idempotency_conflict` | La clé avait été vue avec une requête différente. |
| `400 invalid_request` | Un corps mal formé. `413 payload_too_large` au-delà de 1 Mio. |
| `404 unknown_crew` | Aucune crew hébergée de ce nom. |
| `429 at_limit` + `Retry-After: 5` | La crew est à son `MaxConcurrentRuns`. |
| `503 host_stopping` | Le host s'arrête : rien ne démarre. |

### `GET /runs`, `GET /runs/{id}`, `POST /runs/{id}/cancel`

`GET /runs?crew=&status=&limit=` liste les runs enregistrés, du plus récent au plus ancien, sous la forme `200 { "runs": [ … ] }`, chaque entrée étant l'objet que lit `GET /runs/{id}`, sans `pending_input` (`crew` est résolu vers le nom hébergé sans tenir compte de la casse ; un nom qu'aucun crew hébergé ne porte est utilisé tel quel, car ce peut être la clé de crew d'un autre processus qui écrit dans le même historique, et donne une liste vide si rien ne correspond ; `limit` est ramené entre 1 et 500, 50 s'il est absent ou non numérique ; `status` vaut `running`, `succeeded`, `failed`, `orphaned` ou `waiting_for_input`, toute autre valeur répond `400 invalid_request` ; le filtre s'applique avant `limit`, on obtient donc les `limit` runs les plus récents dans cet état ; `orphaned` est l'état tel que lu, si bien que `status=running` ne liste pas un run tué) ; `GET /runs/{id}` en lit un : `run_id`, `crew`, `status` (`running`, `succeeded`, `failed`, `orphaned`, `waiting_for_input`), `started_at`, `finished_at`, `error`, et `pending_input` (`request_id`, `kind` — `text`, `confirm`, `choice`, `multi_choice` ou `tool_approval` —, `prompt`, `choices?`) tant que le run attend une question ou s'est arrêté dessus. `POST /runs/{id}/cancel` répond `202` et arrête un run en cours (le run se lit alors `failed` : son `run.finished` porte le code de sortie 130), `409 run_not_running` pour un run terminé, `404 unknown_run` pour un id inconnu. Une crew `required` refusée parce que le circuit de décision est coupé finit sur un `run.finished` au code de sortie 69. Les routes de lecture lisent l'historique de runs : avec `Orkeon:RunHistory:Enabled` désactivé, `GET /runs` et `GET /runs/{id}/events` répondent `501 run_history_disabled`, et `GET /runs/{id}` lit encore un run en cours dans ce processus (`running`) et répond `501` pour tout autre id (le daemon active l'historique par défaut).

### `POST /runs/{id}/input`

Répond à la question qu'un run attend (demande `Orkeon:Checkpointing:Enabled`). Corps : `{"request_id": "...", "answer": "..."}` ; `request_id` est facultatif (la question attendue par le run ; pour un run suspendu, la question sur laquelle il s'est arrêté, celle que sa sortie a affichée). `answer` est le texte (une confirmation vaut `yes` ou `no`, plusieurs choix un tableau JSON, une approbation d'outil `allow`, `allow_for_session` ou `deny`). Un `form` de `human_input` est une question durable par question du formulaire, chacune avec son propre `request_id`, répondues tour à tour ; sous `Orkeon:HumanInput:Pause: Suspend` le run se suspend une fois par question, et une reprise ne repose pas les questions déjà répondues. Le run qui attend la question dans ce processus continue : `200 {"status": "delivered"}`. Un run suspendu (délai d'attente écoulé, `Orkeon:HumanInput:Pause: Suspend`) voit la réponse enregistrée : `202 {"status": "recorded"}`, et le run se reprend par [`POST /runs/{id}/resume`](#post-runsidresume) (un run démarré par l'API) ou par `orkeon run <crew> --resume <id>` ; le démon ne reprend pas un run de lui-même, sauf si `Orkeon:Host:Api:ResumeOnAnswer` est activé (voir [`POST /runs/{id}/resume`](#post-runsidresume)). La même réponse donnée de nouveau avant la reprise (un POST rejoué) est le même fait : `200 {"status": "already_answered"}`. Une réponse différente, ou toute réponse une fois la question close : `409 no_pending_input`, `409 request_mismatch` pour une autre question que celle posée, `409 request_id_required` (le message liste les identifiants tenus) quand le run tient plusieurs questions à la fois et que le corps n'en nomme aucune, `400 invalid_request` sans réponse, `413 payload_too_large` pour un corps de plus de 1 Mio, `404` pour un run inconnu, `409 input_unavailable` quand l'hôte ne garde aucun checkpoint. La route passe par la même autorisation que les autres routes `/runs`. `Orkeon:HumanInput:Pause` vaut `Hold` par défaut dans le démon, avec un `HoldTimeout` de 30 minutes (compté depuis la question ; `RunTimeout` ne court pas tant que le run attend, si bien que l'expiration de l'attente, qui suspend le run, est ce qui borne l'attente) ; l'historique du run montre `input.needed` (avec `requestId`) et `input.given`, et un run suspendu finit par `run.finished` `status: waiting_for_input`, `exitCode: 75`.

### `POST /runs/{id}/resume`

Reprend un run suspendu (demande `Orkeon:Checkpointing:Enabled` et l'historique des runs). Pas de corps (`Content-Type: application/json` comme tout POST). `202 {"run_id": "<id>", "status": "running"}` une fois la reprise admise, sa session de checkpoint trouvée et les dossiers du run rouverts (un échec à rouvrir les dossiers répond comme tout démarrage en échec). Le run garde son id et ses événements continuent dans le même historique : un second `run.started` (avec `resumed: true`, visible aussi sur [`GET /events`](#get-events)), puis la suite, `seq` croissant à travers la reprise ; `GET /runs/{id}/events` avec `Last-Event-ID` continue donc simplement, et `GET /runs/{id}` redit `running` jusqu'à la fin du run repris.

Seul un run démarré par `POST /runs` et fini `waiting_for_input` se reprend, et seulement s'il a été enregistré par ce démon (son `run.started` nomme un crew hébergé et porte `hostRunId`) et que sa session de checkpoint existe sous la clé que le crew charge depuis son chemin configuré. Le checkpoint ne garde ni le prompt ni les variables (seulement une empreinte de chaque tâche telle que l'entrée l'a remplie) : le démon reprend donc avec l'entrée enregistrée au premier démarrage. Le `run.started` d'un run hébergé note son `origin` (`api`, un canal de chat, `a2a`) et, pour un run de l'API seulement, son `input` (`prompt`, `variables`) et `inputKept`, qui dit si l'historique a gardé l'entrée non masquée. L'entrée passe par le masquage de l'historique comme toute charge : si le masquage l'a changée (une variable nommée comme un identifiant secret, une valeur qui ressemble à un secret), le run ne peut pas être repris par l'API.

Le run repris est admis par le registre sous son id existant : il compte dans `MaxConcurrentRuns`, s'annule par `POST /runs/{id}/cancel`, est drainé à l'arrêt, et tourne sous `RunTimeout` et dans l'espace de montages propre au crew (`HostedCrewOptions.Mounts`) comme un premier run ; les dossiers du run, gardés quand il a fini en attente (l'âge de rétention ne balaie pas les dossiers d'un run de l'API tant qu'il attend une entrée), sont rouverts. Avant que rien soit enregistré, le démon charge le crew dans une portée à part pour calculer la clé : une reprise refusée laisse l'historique du run intact. Ce que la reprise rejoue ne change pas : la tâche qui a posé la question repart de son début, une question restée sans réponse est reposée (et le run attend de nouveau dans le démon), le repli enregistré pour un formulaire sans réponse est relu comme une réponse (#519) ; les réponses d'un formulaire déjà enregistrées ne sont pas reposées. La route passe par la même autorisation que les autres routes `/runs`.

**Reprendre sur la réponse (`Orkeon:Host:Api:ResumeOnAnswer`, `false` par défaut).** Désactivé, rien de ce qui précède ne change. Activé, quand `POST /runs/{id}/input` enregistre une réponse (le seul cas `202 recorded`), le démon tente la reprise que ferait cette route et répond `202 {"run_id": "<id>", "request_id": "<id>", "status": "resuming"}` une fois la reprise admise : le run est alors exactement un run repris par la route (même id, un second `run.started` avec `resumed: true`, `seq` qui continue). Quand la reprise est refusée, la réponse reste enregistrée et le statut reste `202` : `{"run_id": "<id>", "request_id": "<id>", "status": "recorded", "resume": {"error": "<code>", "message": "...", "retry_after": <secondes>}}`, le run attend toujours, répondu, et le client le reprend plus tard par cette route. `resume.error` est tout code que cette route répond pour ce run à cet instant (`input_required` quand la réponse était pour une autre question que celle sur laquelle le run s'est arrêté, `run_not_resumable`, `unknown_crew`, `at_limit`, `host_stopping`, `resume_check_timed_out`, `run_history_disabled`, `unknown_run`, `run_not_suspended` quand le run est en cours ou a déjà été repris par une autre requête, et `internal_error`, aussi utilisé quand la tentative de reprise elle-même a échoué : le journal de l'hôte en donne le détail) ; `retry_after` n'est présent que si la route enverrait `Retry-After`. Une réponse donnée juste au moment où le run se suspend, alors qu'il libère encore son emplacement, fait attendre le démon et réessayer de lui-même pendant environ dix secondes avant de rapporter `run_settling` (avec `retry_after`). La même réponse postée de nouveau tant que le run attend encore tente de nouveau la reprise : `202 resuming` une fois admise, sinon `200 {"status": "already_answered", "resume": {...}}`, si bien qu'un client réessaie une reprise refusée (`at_limit`) avec la requête qu'il a déjà faite, ou avec cette route. Une seule reprise est jamais admise pour un run : une seconde tentative pendant que la première est en cours lit `run_not_suspended`. `200 delivered` (un run qui tient la question dans ce processus) ne démarre rien. Un client qui a perdu la réponse `resuming` et poste de nouveau la même réponse reçoit `409 no_pending_input` une fois le run repris démarré (la question est close) : il lit `GET /runs/{id}`. Une requête que l'arrêt du host annule pendant la tentative ne reçoit pas de réponse, comme toute requête en cours à ce moment ; sa réponse est enregistrée. Un client qui réessaie nomme `request_id` : une réponse sans lui va à la question que le run attend à cet instant, qui après une reprise peut être la suivante. Un formulaire sous `Orkeon:HumanInput:Pause: Suspend` est repris une fois par question répondue, et chaque reprise relance la tâche qui demandait depuis son début, comme avec la route. La tentative est faite après l'enregistrement de la réponse et ne retient aucune autre réponse ; `/input` répond une fois la reprise admise ou refusée. Le réglage demande ce que demande cette route (les checkpoints, l'historique des runs) ; un run de chat ou A2A ne se reprend toujours pas par l'API.

| Réponse | Quand |
|---|---|
| `409 input_unavailable` | l'hôte ne garde pas de checkpoints (`Orkeon:Checkpointing:Enabled` éteint), comme pour `/input` |
| `501 run_history_disabled` | l'historique des runs est éteint : le démon y lit le crew, l'origine et l'entrée du run |
| `404 unknown_run` | pas de tel run |
| `409 run_not_suspended` | le run tourne (une seconde reprise pendant que la première est en vol comprise), ou a fini autrement que `waiting_for_input`, ou sa session est terminée |
| `409 run_not_resumable` | non enregistré par ce démon (pas de `hostRunId`), non démarré par l'API (un canal de chat, A2A, ou un run enregistré avant que l'hôte garde l'origine), entrée non gardée en clair, pas de session de checkpoint sous la clé actuelle du crew (son nom dans la définition ou son chemin a changé), ou le crew ne se charge plus, ou les dossiers gardés du run manquent |
| `404 unknown_crew` | le crew du run n'est plus hébergé par ce démon |
| `409 input_required` | la question sur laquelle le run s'est arrêté n'a pas encore de réponse enregistrée ; le message nomme son `request_id` |
| `409 run_settling` + `Retry-After: 1` | le run s'est suspendu (son historique lit `waiting_for_input`) mais se règle encore dans le registre, juste après `run.finished` ; réessayer |
| `429 at_limit` + `Retry-After` | le crew est à `MaxConcurrentRuns` |
| `503 resume_check_timed_out` + `Retry-After` | la vérification de la reprise a dépassé l'échéance du run ; le run reste suspendu, réessayer |
| `503 host_stopping` | l'hôte s'arrête |

### `GET /runs/{id}/events`

Les événements du run, depuis l'historique, puis en direct jusqu'à `run.finished`. Avec `Accept: text/event-stream` c'est du SSE : `id: <seq>`, `event: <kind>`, `data: <l'événement, dans la forme fil du bus d'événements de run>`. Sinon c'est du NDJSON (`application/x-ndjson`), un événement par ligne. `?from=<seq>` démarre à ce seq (inclus) ; l'en-tête `Last-Event-ID`, qu'un client SSE envoie en se reconnectant, reprend **après** le seq qu'il nomme et l'emporte sur `from`. `seq` croît strictement dans un run, y compris à travers un `--resume`. Tant qu'un run est silencieux, le flux écrit une trame de maintien toutes les `SseKeepAliveInterval` (un commentaire SSE `: keep-alive`, une ligne vide en NDJSON) : c'est l'écriture qui remarque un client parti, si bien qu'un flux abandonné s'achève au lieu de durer autant que le run. Un client qui se déconnecte achève son flux sans bruit (journal au niveau Debug). Au-delà de `MaxEventStreams` flux à la fois, la réponse est `503 too_many_streams`.

### `GET /crews`

Liste les crews que le host sert, pour qu'un client puisse proposer les noms que prennent `POST /runs` et `GET /runs?crew=`.

```json
{ "crews": [ { "name": "support", "description": "Answers support questions", "max_concurrent_runs": 4, "running": 1 } ] }
```

- `name` : le nom de crew que prennent `POST /runs` et `GET /runs?crew=`.
- `description` : `Orkeon:Host:Crews[].Description` de la configuration, absent quand aucune n'est configurée. Elle n'est jamais lue dans la définition de la crew : la route ne charge aucune crew.
- `max_concurrent_runs` : le `Profile.MaxConcurrentRuns` de la crew.
- `running` : les runs de cette crew en cours dans ce processus, quelle que soit leur origine (API, canal de chat, A2A). C'est le compte que l'admission compare à la limite : `running == max_concurrent_runs` signifie que le prochain `POST /runs` répond `429 at_limit`.
- Ordre : celui de `Orkeon:Host:Crews`. `Path` et `Mounts` ne sont jamais exposés (ce sont des chemins physiques du serveur).

La route a la même authentification que les routes `/runs` (`401` sans identifiants quand un schéma est configuré), et la garde navigateur (`421`, `415`) s'applique comme sur toute route. Elle ne lit pas l'historique de runs : elle fonctionne avec `Orkeon:RunHistory:Enabled` désactivé (pas de `501`) et pendant l'arrêt du host. Toute autre méthode sur `/crews`, et tout `/crews/{name}`, répond `405 method_not_allowed`. Un chemin inconnu répond toujours `404` sans identifiants.

### `GET /events`

Un seul flux pour tout le host : les événements d'état des runs de ce daemon, de sorte qu'un client qui suit plusieurs runs tient une connexion au lieu d'une par run. Il ne porte que `run.started`, `run.finished`, `input.needed` et `input.given` ; les événements de tâche, d'outil, de LLM et de coût restent sur `GET /runs/{id}/events`. Le format est celui du flux d'un run : avec `Accept: text/event-stream` c'est du SSE (`event: <kind>`, `data: <json>`, et **pas** de ligne `id:`), sinon du NDJSON (`application/x-ndjson`), un objet JSON par ligne. Le même battement est écrit toutes les `SseKeepAliveInterval` (`: keep-alive` en SSE, une ligne vide en NDJSON), et un premier dès la connexion : il envoie les en-têtes de la réponse, et un client qui les a reçus est abonné. À la différence du flux d'un run, il ne se termine pas avec un run : il vit jusqu'à ce que le client parte (il se termine alors sans bruit) ou que le host s'arrête.

Chaque trame est `{"run_id": "...", "crew": "support", "event": { ... }}`, où `event` est la forme fil de l'événement de run comme sur le flux par run (`v`, `seq`, `ts`, `kind`, `crewId`, `agentId`, `correlationId`, `causationId`, puis les propriétés du payload), avec une différence : c'est un flux d'état, donc sa copie de `run.started` ne porte dans son payload que `target`, `crewKey`, `hostRunId`, `origin` et `resumed` (quand il est vrai). L'entrée de l'appelant (`input`, `inputKept`) et `idempotencyKey`, `requestHash` n'y figurent pas ; l'historique et `GET /runs/{id}/events` gardent l'événement entier. Le payload passe par la même rédaction que l'historique. Le `seq` d'une trame est celui que l'historique enregistre pour cet événement : un run repris émet sur ce flux un second `run.started` avec `resumed: true`, puis son `run.finished`, et ses trames prolongent le `seq` de la première moitié, comme l'historique et `GET /runs/{id}/events`. Sans historique des runs, `seq` est le compte propre du run à partir de 1 (l'API ne reprend aucun run sans l'historique : un id de run ne repart donc jamais de zéro dans ce processus). `?crew=<nom hébergé>` limite le flux à un crew hébergé ; il est comparé sans tenir compte de la casse et résolu vers le nom hébergé, comme `GET /crews` et `POST /runs`, et un nom qu'aucun crew hébergé ne porte répond `404 unknown_crew`.

- **Source.** Un observateur en processus auquel publient les runs du daemon lui-même : ceux que démarrent `POST /runs`, les canaux de chat, A2A et ainsi de suite. Un run qu'un autre processus enregistre dans le même historique (`orkeon run`) n'y apparaît jamais. Il ne lit l'historique que pour numéroter les trames d'un run repris : il fonctionne avec `Orkeon:RunHistory:Enabled` à `false`.
- **Autorisation.** Comme les routes `/runs` : derrière l'authentificateur (`401` sans le justificatif quand un schéma est configuré), et la garde navigateur s'applique. Toute autre méthode sur `/events`, et tout `/events/{x}`, répond `405 method_not_allowed`.
- **Plafond.** Il partage le budget `MaxEventStreams` avec les flux par run ; au-delà, la réponse est `503 too_many_streams` avec un `Retry-After`.
- **En direct seulement.** Pas de rejeu, ni `Last-Event-ID` ni curseur (`seq` est propre à un run). Un client qui a été déconnecté se remet à jour par les routes de lecture. Après s'être connecté, ou reconnecté : **ouvrir le flux d'abord**, puis lire `GET /runs?status=running` et `GET /runs?status=waiting_for_input` (et `GET /runs/{id}` pour un `pending_input`) pour rattraper ce qui a changé pendant son absence. Ouvrir le flux avant de lire ne laisse rien tomber entre les deux.
- **Un client lent.** Chaque flux a un tampon borné de 1024 trames. Un flux qui prend ce retard est terminé par le host, qui ferme aussitôt la connexion (un client qui a cessé de lire sans fermer ne garde pas sa place dans `MaxEventStreams`) : le client se reconnecte et se remet à jour comme ci-dessus.
- **`orphaned`.** Un run trouvé `orphaned` (son processus a disparu sans `run.finished`) n'est jamais annoncé sur le flux : `orphaned` ne se voit que sur `GET /runs`.

## Idempotence

`idempotency_key` (de 1 à 255 caractères) rend `POST /runs` rejouable sans risque.

- **Ce qui est comparé.** La clé, et un SHA-256 de la requête (la crew telle que le host la nomme, le prompt, les variables triées par nom). Même clé et même hash : l'id du premier run, `200`. Même clé, autre hash : `409`.
- **Concurrence.** Deux requêtes de même clé qui arrivent en même temps démarrent **un** run : la première réserve la clé sous un verrou avant de rien démarrer, la seconde attend ce démarrage et répond avec l'id du run de la première. Une tentative refusée (`429`, `503`, `404`) libère la clé : le client peut la retenter.
- **Où vivent les clés.** En mémoire, pendant `IdempotencyTtl` (24 heures par défaut, comptées depuis le démarrage du run), au plus `IdempotencyMaxKeys` — les plus anciennes terminées partent d'abord. La clé et le hash sont aussi écrits dans l'événement `run.started` du run, dans l'historique.
- **À travers un redémarrage.** Au démarrage de l'API, les clés des runs que l'historique détient sur le dernier `IdempotencyTtl` (les 1000 plus récents) sont relues : un rejeu après redémarrage répond donc encore `200` sur le même run. Cela dure autant que l'historique garde le run (rétention de `Orkeon:RunHistory`) et que le TTL n'est pas écoulé. **Avec l'historique désactivé, un redémarrage oublie toutes les clés**, et un rejeu démarre un nouveau run. Un historique illisible au démarrage coûte les clés d'avant le redémarrage, pas le démarrage ; un avertissement le dit.
- Un run envoyé sans clé n'est jamais dédupliqué.

## Hors de cette API

Reprendre sur la réponse elle-même est désactivé par défaut : `/input` répond `202 {"status": "recorded"}` pour un run suspendu, et la reprise est une seconde requête, explicite (`POST /runs/{id}/resume`) ; reprendre sur la réponse est un réglage (`Orkeon:Host:Api:ResumeOnAnswer`, désactivé par défaut), et désactivé le démon ne reprend jamais un run de lui-même. Un run de chat ou A2A ne se reprend pas par l'API : `orkeon run <fichier du crew> --resume <id>` le reprend, sans conversation. Le flux des jetons LLM du run non plus : les événements portent la progression des tâches et des outils que publie le bus d'événements.
