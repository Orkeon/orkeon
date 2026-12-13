> 🇬🇧 [English version](../../architecture/scripting.md)

# DSL de scripting — architecture

Le DSL de scripting d'Orkeon est un langage à syntaxe TypeScript embarqué dans le runtime,
implémenté par le projet `Orkeon.Scripting` (et exposé via la CLI `orkeon`).
C'est la manière recommandée d'écrire des crews quand on ne veut pas écrire de C#.

## Pourquoi un DSL

Les auteurs familiers de l'outillage frontend bénéficient d'une expérience d'écriture
en fichier unique (`.ork.ts`) sans étape de compilation de leur côté : le runtime
confie le fichier à esbuild — qui supprime les types et, quand le fichier est sur disque,
assemble ses imports relatifs — et exécute le JavaScript résultant dans Jint avec des
limites de sandbox. Le DSL expose toute la surface d'Orkeon — agents, crews,
tâches, outils personnalisés, machines à états, graphes, événements, locks, hooks de
cycle de vie — via des builders fluents et des déclarations littérales.

## Sa place dans la Clean Architecture

`Orkeon.Scripting` dépend de `Orkeon.Domain`, `Orkeon.Application`,
`Orkeon.Infrastructure` et `Orkeon.Rag.Abstractions` (l'espace de noms `rag.*`).
Il ne modifie pas ces couches : c'est un adaptateur opt-in qui traduit les appels
côté JS en invocations de domaine existantes. Le projet n'enregistre rien lui-même
en DI : la CLI, le runner partagé et le REPL
(`AddScriptCommands`, voir [Commandes CLI en TypeScript](./cli-ts-commands.md))
construisent eux-mêmes le `ScriptHost`. Une application .NET qui exécute une crew
dans le processus utilise `AddOrkeonScripting()` (`Orkeon.Hosting`, livré dans le
paquet `Orkeon.Scripting`), qui enregistre `ICrewScriptRunner`
([Hébergement — exécuter un crew dans le processus](../reference/hosting.md#exécuter-un-crew-dans-le-processus)).

```
src/
└── scripting/
    ├── Orkeon.Forge/             ← l'atelier et la galerie de cas d'usage comme bibliothèque (`ORKEXP011`, [guide](../guides/forge-library.md))
    ├── Orkeon.Scripting/         ← cette couche (runtime Jint + bindings)
    │   ├── ScriptHost.cs
    │   ├── JsEngineFactory.cs
    │   ├── ScriptingHostPorts.cs ← porte de permissions + puits de deltas fournis par l'hôte
    │   ├── Adapters/             ← JsCrewConfigurationAdapter (le passage déclaratif → CrewConfiguration)
    │   ├── Builders/             ← JsAgentBuilder, JsCrewBuilder, JsTaskBuilder, JsToolBuilder
    │   ├── Bindings/             ← enregistrements globaux (agentBuilder, crewBuilder, llm, tools, rag, …)
    │   ├── Runtime/              ← JsCrew, JsExecutionContext, JsAgentContext, JsLlmFacade, …
    │   ├── Orchestration/        ← JsStateMachine, JsStateGraph
    │   ├── ErrorPolicy/          ← JsErrorAction, ErrorCodeMapper
    │   ├── Exceptions/           ← les exceptions typées du runtime (StateMutationOutsideWithException, …)
    │   ├── Internal/             ← JsHostError, fabriques de trampolines JS
    │   ├── Configuration/        ← ScriptingLimitsOptions, ScriptingToolchainOptions
    │   ├── Versioning/           ← la directive `/// <reference orkeon-script="1.0" />` ou `// @orkeon-script 1.0`
    │   ├── Telemetry/            ← ScriptingActivitySource
    │   ├── Testing/              ← doublures LLM / outil (non exposées aux scripts)
    │   ├── Toolchain/            ← IScriptTranspiler, PassThroughTranspiler (esbuild derrière eux, interne)
    │   └── Typings/              ← les déclarations *.d.ts
    └── Orkeon.Scripting.Cli/     ← l'outil `orkeon` : `run`, `quickstart`, `init`, `doctor`, `settings`, `llm`, `rag`, `eval`, `forge`, `usecases`, `email`, `drive`, `chat`, `typings`, `mcp`, `bridge`, `runs`
```

## Démarrage rapide

Les tutoriels exécutables vivent dans [`examples/scripting/`](https://github.com/Orkeon/orkeon/tree/main/examples/scripting)
(du hello world aux littéraux FSM/graphe et au RAG). De bout en bout :

```bash
dotnet build src/scripting/Orkeon.Scripting.Cli/Orkeon.Scripting.Cli.csproj
dotnet run --project src/scripting/Orkeon.Scripting.Cli -- run examples/scripting/01-hello-world.ork.ts
```

La CLI émet le résultat du script en JSON sur stdout ; les codes de sortie suivent la
convention habituelle (`0` ok, `1` erreur de script, `2` erreur runtime, `130` annulé ;
`75` quand un run de crew s'arrête sur une question humaine durable ; `69` quand une crew est refusée
parce qu'elle a besoin de System One et que le circuit de décision est coupé, tandis qu'une crew `optional` reprise
sous l'autre circuit que celui de ses décisions enregistrées sort en `1`, voir [la référence CLI](../reference/cli.md)).

Le même verbe `run` accepte aussi un **crew YAML** — la cible sélectionne
la voie (`.yaml`/`.yml` **ou un dossier portant une crew multi-fichiers** → le runner de
crew partagé ; tout autre fichier → DSL de scripting). Un script qui affecte
`globalThis.crew` est une définition de crew *déclarative* et part lui aussi vers le runner
partagé, comme le YAML ; les autres tournent sur l'hôte de scripting
([les deux formes](../reference/scripting-dsl.md#les-deux-formes)) :

```bash
dotnet run --project src/scripting/Orkeon.Scripting.Cli -- run examples/09-experimental/llm-response-format/crew.yaml
```

Pour les crews YAML et les scripts déclaratifs, l'outil délègue au runner one-shot
partagé (le `RunnerExecution` d'`Orkeon.Hosting`), donc les drapeaux propres au YAML
s'appliquent : `-V/--var KEY=VALUE`, `--initial-context`, plus les drapeaux partagés
`--settings/--mount/--mount-id/--allow-external-mounts/--verbose/--llm-log[-path]` et les
drapeaux diagnostics/protocole (`--validate`, `--list-tools`, `--events jsonl`,
`--stream`, `--client`). Les drapeaux des scripts procéduraux (`--inputs`, `--inputs-file`,
`--memory-limit-mb`) sont ignorés sur cette voie — un script déclaratif le signale sur
stderr. Le runner partagé affiche la sortie du crew sous une bannière
`=== Crew Output ===` au lieu d'un `result` JSON. Toutes les options :
[la référence du CLI](../reference/cli.md#orkeon-run).

## Récapitulatif de l'API

Deux pages s'appuient dessus : [Écrire une crew en TypeScript](../guides/write-a-crew-in-typescript.md)
pour le récit, et la [Référence du DSL de scripting](../reference/scripting-dsl.md) pour le
tableau méthode par méthode — dont la colonne que les déclarations ne peuvent pas porter :
**laquelle des deux formes de script honore réellement chaque méthode**.

Les déclarations sont la référence. Elles sont livrées avec le DSL, ce sont elles que lit
votre éditeur, et elles vivent sous `src/scripting/Orkeon.Scripting/Typings/` —
concaténées au build en un seul `orkeon.d.ts`, que l'outil `orkeon` embarque et écrit à côté
de votre projet avec `orkeon typings` ([Référence](#référence)).

| Concept | Où regarder |
|---------|---------------|
| `agentBuilder()` / `crewBuilder()` / `taskBuilder()` (avec `.decision()` et `.when()`) / `toolBuilder()` | `agent.d.ts`, `crew.d.ts`, `task.d.ts`, `tool.d.ts` |
| `ExecutionContext` et `AgentContext` (`ctx.llm`, `ctx.memory`, `ctx.fileSystem`, A2A, locks, spawn) | `context.d.ts` |
| `ctx.llm.act` — la boucle LLM ⇄ appels d'outils, et ses `ActOptions` | `context.d.ts` |
| Événements (`ctx.events.queue` / `ctx.events.topic`) | `events.d.ts` |
| Formes littérales `stateMachine` / `stateGraph` | `fsm.d.ts`, `graph.d.ts` |
| `onError`, `ErrorAction`, codes d'erreur | `agent.d.ts`, `errors.d.ts` |
| Les globales échangées entre le runner et le script (`crew`, `inputs`, `result`) | `globals.d.ts` |
| La directive de version `/// <reference orkeon-script="1.0" />` ou `// @orkeon-script 1.0` | `orkeon-script.d.ts` |
| Hooks de cycle de vie (`onAgentStart`, `onCrewComplete`, …) | `agent.d.ts`, `crew.d.ts` |
| `onCommand` — répondre par nom aux commandes CLI dispatchées | [cli-ts-commands.md](../architecture/cli-ts-commands.md#côté-agent--oncommand) |
| Namespace intégré `tools.X(...)` | `tools.d.ts`, `tools.generated.d.ts` (écrit par `BuiltInToolTypings` depuis les outils qu'un run enregistre, épinglé par `BuiltInToolTypingsTests`) |
| Les réglages de modèle de l'agent (`llm.default_`, `llm.model(...)`, `llm.profile(...)`, `llm.profiles`) | `llm.d.ts` |
| RAG (`rag.ingest`, `rag.query`, `rag.retrieve`) | `rag.d.ts` |

## Outils autonomes dans act

Un outil construit avec `toolBuilder()` et attaché à un agent par `withAutonomousTool` est proposé
au modèle dans la boucle `act` du REPL. Le garde-fou de permissions le traite d'après ce que le
script a déclaré, et rien d'autre (épinglé par `ReplAutonomousToolActTests`) :

- **Proposé et exécuté.** Un outil déclaré avec `access("read")` est proposé au modèle ; son
  `execute` peut appeler `tools.fileRead(...)` et la valeur retournée parvient au modèle encodée
  en JSON dans le résultat de l'outil.
- **L'`access` déclaré est la seule entrée du garde-fou.** `read` est autorisé. Un outil `edit` est
  refusé en mode `plan` et soumis à confirmation en mode `default` : la demande passe par le canal
  d'approbation, et sous `orkeon run`, qui n'en a pas, un Ask devient un Deny
  (`ModePermissionGate.cs`). Un outil sans `access` déclaré compte comme une écriture, par défaut
  restrictif.
- **Une approbation par appel initié par le modèle.** Les appels `tools.*` faits dans `execute` ne
  sont pas redemandés : approuver l'outil du script couvre ce que fait son corps.

## Options de act

Six options de `ctx.llm.act(prompt, options)` règlent la boucle elle-même (la liste complète est
`ActOptions` dans `context.d.ts`). Elles sont fixées au début de l'appel (une `ActSession` par appel) :

- **`tools: ["file_read"]`** n'offre au modèle que ce sous-ensemble des outils de l'agent. Un nom que
  l'agent ne possède pas lève `UnknownToolError` avant que le modèle soit interrogé. Un appel que le
  modèle fait à un outil que l'appel n'offre pas reçoit aussitôt `ERROR: tool '<name>' is not available to
  this agent.` : ni la porte de permission ni `onToolCall` ne le voient, et aucune approbation n'est demandée.
- **`effort: "low" | "medium" | "high" | "xhigh" | "max"`** règle la réflexion du fournisseur pour l'appel
  (`LlmConfig.Thinking`, activée avec cet effort). Le même `effort` est accepté par les autres appels
  `ctx.llm`, par `LlmConfig.with({...})` (`llm.default_.with({ effort })`) et par `agentBuilder().effort(level)` ; toute autre valeur est refusée
  avec `effort must be low|medium|high|xhigh|max`. `agentBuilder().effort(...)`, `LlmConfig.with({ effort })` et
  `taskBuilder().withEffort(...)` prennent aussi `"auto"` (le choix de System One au début de chaque tâche, #439) et
  refusent toute autre valeur avec `effort must be low|medium|high|xhigh|max|auto, not '<value>'` ; un appel `ctx.llm`
  refuse `"auto"`, un choix se faisant par tâche, jamais par appel ; un corps qui n'exécute aucune tâche en demande un lui-même avec `ctx.llm.pick(request, { profile, effort })` (#460, [DSL de script](../reference/scripting-dsl.md)), par l'`ISystemOnePicker` de l'hôte (`ORKEXP008`) résolu depuis la portée du run, et passe la réponse à ses appels. Anthropic prend les cinq niveaux ; un fournisseur dont le
  champ en connaît moins (ses `EffortLevels` déclarés : les trois par défaut pour `think`
  d'Ollama, Gemini, Azure OpenAI et Mistral ; jusqu'à `xhigh` pour OpenAI et Grok ; les cinq pour Z.ai, Anthropic, OpenRouter, DeepSeek, Kimi, Qwen, Together AI, Hugging Face, MiniMax et Mammouth AI), ou un modèle qui en prend moins (la table par modèle de `docs/fr/architecture/llm-providers.md`), envoie le plus haut niveau que les deux prennent en dessous de celui demandé, et le dit dans un
  avertissement, jamais un changement silencieux.
  Le cache de prompt se demande de la même façon sur un agent, `agentBuilder().cache({ systemPrompt: true, tools: true,
  ttl: "1h" })` ou `llm.default_.with({ cache: { systemPrompt: true } })`, reporté sur le bloc YAML `cache:`
  (`LlmCacheConfig` ; `conversation` met aussi les messages en cache et, omis, suit les deux autres, #490) ; un `ttl` autre que `5m`/`1h`, un `ttl` sur rien de mis en cache ou une clé inconnue lève une
  erreur. Comme `effort` sur le builder, il façonne la configuration déclarée de l'agent (ses tours dans un
  équipage) et ses appels `ctx.llm`, l'option `effort` ou `cache` propre à un appel l'emportant (#254).
- **`onToolCall(call)`** s'exécute avant chaque appel d'outil, avant la porte de permission, qui juge
  l'entrée que le rappel renvoie : un script qui ramène le `C:\proj\a.ts` d'un modèle à `/workspace/a.ts`
  fait juger le chemin canonique, une fois (#303). Il renvoie `"allow"` (la porte juge l'appel tel
  qu'il est venu) ; `"ask"` (une fois l'appel admis par le mode, il passe par le canal d'approbation
  comme une édition en mode `default`, et une réponse négative vaut refus) ; `{ deny: raison }` (l'appel
  ne s'exécute pas et la porte n'est pas consultée, le modèle lit `DENIED: <raison>`) ; ou `{ input }`
  (la porte juge l'entrée réécrite, et l'appel s'exécute avec elle). Un rappel qui lève une exception refuse avec le message de l'exception ; toute autre valeur
  renvoyée (rien compris) refuse aussi, et `"ask"` sans porte de permission refuse.
- **`onToolResult(call, result)`** s'exécute après chaque appel d'outil avec l'appel et son résultat (le
  JSON analysé, ou le texte s'il n'est pas du JSON). Un `{ context: "..." }` renvoyé remplace la ligne
  montrée au modèle pour ce résultat ; ne rien renvoyer la conserve. À travers le pipeline d'invocation de
  l'hôte (le REPL, `orkeon run`), un appel que le Guardian ou la porte de permission a refusé (refus d'un
  opérateur compris) est aussi un résultat, `DENIED: …`, et `onToolResult` s'exécute dessus ; sans le
  pipeline, et pour un appel refusé par `onToolCall`, un appel refusé ne l'atteint jamais.
- **`onContextPressure(pressure)`** élague les résultats d'outil périmés de la boucle (#327). Avant un tour
  du modèle, dès que les messages de la boucle dépassent `contextPressure.thresholdTokens` (caractères / 4,
  100000 par défaut) et qu'il reste des résultats anciens, il reçoit `{ usedTokens, thresholdTokens,
  usedTokensByKind: { tool }, calls }` (chaque appel : `id`, `name`, `input`, `resultChars`, `age` en tours
  du modèle). Seuls les résultats d'outils de lecture (`ToolAccess.Read`) exécutés sont proposés : en
  relancer un est sans effet, à la différence d'une écriture, d'une commande ou d'un appel refusé. Les
  `contextPressure.keepRecent` derniers messages (des messages, pas des tours, 4 par défaut), un résultat
  repris d'un `act` précédent et un résultat qu'un verdict a déjà tranché ne sont jamais proposés. Il
  répond par identifiant d'appel : `"keep"`, `"head"` (les `contextPressure.headChars` premiers
  caractères, 1000 par défaut) ou `"drop"`. Un résultat élagué laisse une ligne qui nomme l'appel (son
  entrée coupée à 200 caractères), dit ce qui a été coupé et que l'appel peut être relancé, pour que le
  modèle ne prenne jamais l'absence pour un résultat vide ; l'appel lui-même reste dans les messages. Un
  appel omis est conservé et proposé de nouveau ; un rappel qui lève, ou un retour qui n'est pas un objet,
  n'élague rien. L'estimation compte le texte, les appels d'outil et le raisonnement des messages, ni les
  images ni les schémas d'outils. `token_budget` lit le tampon de session, qui ne voit jamais les messages
  de la boucle : il ne mesure pas cette pression. Une coupe ou un retrait retire aussi la pensée signée (Anthropic)
  du message élagué et de chaque message suivant (#498).
- **`prune: true | { fillShare, keepRecentMessages, headChars }`** donne à la boucle l'élagage des anciens
  résultats d'outils de lecture de l'orchestrateur (`Orkeon:Compaction:Prune`, #461), par l'`IConversationPruner`
  de l'hôte (l'étape même des boucles d'équipage, expérimental `ORKEXP009`). Avant chaque tour du modèle dont
  le prompt estimé atteint `fillShare` de la fenêtre utile de l'appel, le modèle de décision juge chaque
  résultat d'une lecture que cet appel a exécutée, hors des `keepRecentMessages` derniers messages et auquel
  un tour du modèle a répondu depuis, sur son seul appel ; tous les lots d'un tour sont demandés ensemble.
  `true` prend les nombres de l'hôte, un objet les remplace dans les mêmes bornes (`fillShare` au-dessus de 0
  et au plus 1, `keepRecentMessages` 0 ou plus, `headChars` 1 ou plus). Sans `prune`, aucun appel de décision
  n'est fait, quoi que dise `Enabled` ; circuit de décision coupé, rien n'est demandé et le run avertit une
  fois ; une crew en `decision.mode: none` n'élague rien, sans appel ni avertissement, et un hôte qui ne fournit
  aucun élagueur ignore `prune` avec un avertissement. Un élagage qui a coupé ou retiré un résultat émet `agent.pruned`, et `result.pruned` (`offered`,
  `judged`, `kept`, `cut`, `dropped`, `freedTokens`) totalise la boucle sur chaque issue (interrompue, épuisée
  et budget épuisé comprises) ; il est absent quand rien n'a été jugé. `prune` à côté d'`onContextPressure`
  ou de `contextPressure` lève `InvalidScriptError` en nommant les deux. Un élagage retire aussi la pensée signée
  (Anthropic) du message élagué et de chaque message suivant (#498).

Les rappels s'exécutent sur le thread du moteur, par la même pompe que les outils de script (voir
le modèle de threading ci-dessous) ; `onToolCall` passe toujours avant la porte de permission.

## Le budget de tokens d'act

`budget({ tokens })` est une somme courante : chaque appel de chat de la boucle ajoute son prompt et sa
complétion (le total du fournisseur). Chaque appel renvoie tout le contexte, si bien que le contexte est
compté de nouveau à chaque appel : un tour de n appels dont le contexte croît régulièrement le paie
environ n fois, et le chiffre ne borne ni la taille de la conversation ni ce qu'un fournisseur facture
avec son cache. Chaque appel journalise la somme courante à côté de la limite (`act: agent '<nom>' call
used <n> tokens, running sum <somme>/<limite> tokens over <n> calls`, Information), ou, sans plafond de
tokens, le dit (`running sum <somme> tokens over <n> calls, no limit`).

`budget({ contextTokens })` compte le contexte une fois (#224) : chaque appel ajoute sa complétion plus
le moindre de la part de son prompt que le cache n'a pas servie (`cacheHitTokens`, tout son prompt quand le
fournisseur ne rapporte aucun hit) et de ce dont son prompt a crû depuis l'appel précédent de la même
conversation, si bien qu'un cache qui ne sert qu'une part du prompt précédent (le prompt système et les
outils) ne fait jamais repayer la conversation : chaque
`ctx.llm.act` est sa propre conversation, dont le premier appel compte son prompt moins son hit de cache, si bien que des acts
à la suite ou en même temps sur un même budget paient chacun leur propre contexte (jamais moins que zéro :
un contexte compacté n'ajoute rien). Un tour de n appels sur un contexte de c tokens dépense environ c plus
ses complétions. Un fournisseur qui ne rapporte ni prompt ni complétion compte l'appel en entier, comme
`tokens`. Seul, il laisse `tokens` sans plafond ; posé avec lui, le premier épuisé termine l'act, de la même
façon. Chaque appel journalise aussi `act: agent '<nom>' context counted once <somme>/<limite>
contextTokens` quand il est posé.

Quand la somme, ou le contexte compté une fois, atteint la limite, l'act n'échoue pas. Un appel dont les tokens la dépassent garde sa
réponse : une réponse finale est rendue telle quelle. Les appels d'outils qu'il demande ne s'exécutent
pas : une fois le budget épuisé aucun autre outil ne tourne, à la dernière itération aussi, et l'act se
termine par un dernier appel de chat qui ne peut appeler aucun outil, après un tour utilisateur qui dit
au modèle que son budget est épuisé et lui demande de répondre maintenant avec ce qu'il a. Cet appel
garde les outils de la boucle déclarés avec `ToolMode.None` — un historique qui contient des appels
d'outils les exige chez Anthropic, qui reçoit `tool_choice: none`, comme les providers compatibles
OpenAI ; Ollama, qui n'a pas ce réglage, ne reçoit aucun outil. Cette réponse est le résultat de l'act,
avec `budgetExhausted: true` ; un appel d'outil qu'elle rend malgré tout n'est jamais exécuté, ses
tokens sont comptés mais ne lancent aucune autre conclusion, et elle est gardée même quand elle se
termine après la limite de temps mural. Un avertissement journalise que le budget est épuisé. Quand ce
dernier appel échoue, ou ne répond rien, l'act rejette avec `BudgetExhaustedError`, dont le message
nomme ce qu'il a compté : `Token budget exhausted: <somme> tokens sent and received over <n> calls
(limit <limite>)`, ou sous `contextTokens` `Token budget exhausted: <n> context tokens (the lesser of each
prompt's growth and its uncached part, plus every completion) over <n> calls (limit <limite> contextTokens)` ;
les deux sont sur la dimension `tokens`. Les autres dimensions (appels d'outils, temps mural, profondeur de délégation)
rejettent toujours à la garde, et `maxIterations` termine toujours par `exhausted: true`. Un nombre
d'enfants épuisé n'est pas vérifié à la garde : il refuse seulement le lancement suivant, un appel
`spawn_agent` que le modèle lit comme une erreur d'outil, et l'act continue.

## Agents enfants : `spawn_agent` et `ctx.spawnBackground`

- **`spawn_agent`** est un outil appelable par le modèle, toujours proposé dans `act`. Il exécute un
  agent nommé de la crew comme enfant (`{ "agent", "input" }`) et renvoie sa sortie. L'enfant tourne
  sous un budget enfant (profondeur de délégation + 1). Un run qui ne nomme aucun budget garde les
  valeurs par défaut d'`AgentExecutionBudget` pour la profondeur de délégation et le nombre de spawns
  (profondeur 2, 3 spawns, comptés par run d'agent : chaque tentative et chaque hook) et ne fixe ni
  horloge, ni plafond d'appels d'outils ou de tokens, comme son act n'en fixe aucun : un spawn tardif
  n'est pas refusé faute de temps, et son enfant n'y est pas tenu. Un `budget({...})` qui omet une
  dimension lui donne cette même valeur, pour ses `act` comme pour ses spawns : nommer
  `spawnedAgents` ou `delegationDepth` seul n'ajoute ni horloge, ni plafond d'appels d'outils ou de
  tokens ([clés de `budget`](../reference/scripting-dsl.md)).
  Un refus (profondeur ou budget de spawn épuisé, agent inconnu) est un résultat d'outil en échec que
  le modèle lit, jamais une exception.
  Les `act` de l'enfant tournent sous le plus strict de leur propre `permissionMode` et de celui de
  l'`act` qui l'a lancé (plan, dontAsk > default > acceptEdits > bypassPermissions), comme une
  délégation de crew ; sous plan ou dontAsk le lancement lui-même, une écriture, est refusé, sauf le
  lancement d'un agent déclaré `readOnly()`, qui est une lecture : les acts de cet enfant tournent en
  `plan` quel que soit le mode de son lanceur, et un act en `plan` ne démarre jamais un agent qui n'est
  pas en lecture seule, porte ou pas. Les appels `spawn_agent` d'un même message du modèle qui lancent
  des agents déclarés `readOnly()` (ce qui se décide sur les arguments de l'appel) rejoignent le groupe
  parallèle de ce message avec ses lectures autorisées, et s'exécutent ensemble (au plus
  `MaxParallelToolCalls` à la fois, 4 par défaut, et dans la `concurrency(n)` de la crew). Quand un groupe
  lance deux enfants ou plus, chaque enfant prend son propre jeton de la porte de la crew et le lanceur
  rend le sien pendant le groupe, pour le reprendre ensuite ; plusieurs attentes d'un même run qui le
  rendent en même temps le partagent, et le jeton est repris quand la dernière d'entre elles se termine.
  Ainsi `concurrency(1)` les exécute l'un après l'autre sans blocage. Un groupe qui ne compte qu'un
  lancement (à côté d'un `file_read`, par exemple) exécute cet enfant sous le jeton du lanceur, comme
  avant. Les résultats reviennent dans l'ordre des appels. Tout autre lancement est une barrière et
  s'exécute seul. Quand un `onToolCall` réécrit un appel d'un groupe parallèle de sorte qu'il n'y a plus
  droit, tout le groupe s'exécute un appel après l'autre. Deux lancements du même agent s'exécutent
  toujours l'un après l'autre, car un agent tourne une instance à la fois : le second enfant prend son
  jeton de la porte avant d'attendre l'agent, si bien qu'il détient un jeton pendant qu'il attend. Des enfants du
  fournisseur `agent-cli` tournent en parallèle sur un même abonnement : baisser `MaxParallelToolCalls`
  ou `concurrency(n)` si ses limites de débit refusent. Ce qu'un
  enfant lancé démarre par `ctx.spawnBackground`, et un `crew.send` ultérieur, gardent ce plancher.
  L'exécution est du travail du moteur : elle passe par la pompe racine, comme les outils de script
  (voir le modèle de threading ci-dessous).
- **`ctx.spawnBackground(agent, input)`** démarre un agent de la crew en arrière-plan et renvoie son
  ticket (`{ id, agent }`) aussitôt. Sa complétion arrive dans la boîte de réception du contexte de
  script, et le tour suivant d'`act` la lit comme un message utilisateur : `agent <name> completed: <text>`
  ou `agent <name> failed: <reason>`. Un enfant que le runtime a annulé (la fin de l'`act` qui le
  possède, ou `crew.stop` sur son instance) ne poste rien : son ticket cesse seulement de compter
  comme actif. Un enfant qui s'est terminé ou a échoué de lui-même est livré, y compris une
  complétion arrivée en même temps que l'annulation.
- **`waitFor: "children"`** (option d'`act`) : quand le modèle répond alors que des enfants en
  arrière-plan tournent encore, la boucle les attend et réinjecte leurs messages, en rendant le jeton
  de la porte de la crew du lanceur pendant l'attente. Les enfants encore actifs à la fin d'`act` sont
  annulés, et un `act` ultérieur ne lit rien d'eux ; les enfants démarrés hors de tout `act` ne sont
  pas annulés.
- **`ctx.waitForChildren()`** se résout dès qu'aucun enfant en arrière-plan du contexte ne tourne
  (aussitôt s'il n'y en a aucun) et se rejette quand le run est annulé. Pendant l'attente, le contexte
  rend son jeton de la porte de la crew, comme `waitFor: "children"`, et le reprend avant de se
  résoudre : un enfant orchestrateur qui attend ses propres enfants hors de tout `act` ne garde aucun
  créneau dont ils ont besoin, si bien que deux d'entre eux sous `concurrency(2)` se terminent tous
  les deux au lieu de se bloquer (un enfant en arrière-plan prend son propre jeton, un enfant de
  `spawn_agent` bloquant utilise celui de son lanceur). Les messages de complétion restent dans la
  boîte de réception : l'`act` suivant les lit. Elle ne chevauche jamais un `act` du même contexte, dont les
  tours de modèle tournent sur le jeton : appelée pendant un act, elle se rejette, et un act lancé
  pendant l'attente lève une erreur. Toute autre attente (sonder `crew.instances()`, une minuterie)
  garde le jeton.
- **Une instance par agent.** Un agent tourne une instance à la fois (un sémaphore d'instance par
  agent, pris après le jeton de la crew ; `agentBuilder().concurrency(n)` refuse `n > 1`). Deux enfants
  d'un même agent, qu'ils viennent de `spawn_agent` ou de `ctx.spawnBackground`, s'exécutent l'un après
  l'autre : une répartition censée se chevaucher nomme des agents distincts. Un lancement ou un `ctx.delegate`
  depuis le corps d'un agent n'est refusé comme récursif (`RecursiveAgentInvocationError`) que si son agent est
  l'appelant ou l'un des agents qui ont lancé l'appelant ou lui ont délégué ; une chaîne qui passe par
  `crew.runAgent` n'est pas suivie. `crew.runAgent`, `crew.send` et ce que lance un hook lisent plutôt la
  dernière exécution vivante de la crew. Deux exécutions qui lancent chacune l'agent de l'autre au même moment
  s'attendent l'une l'autre : le runtime ne détecte pas ce cycle.
- **Budget de spawn, par lanceur.** Chaque lancement est imputé à l'allocation du lanceur lui-même
  (`spawnedAgents`, 3 par défaut quand aucun budget n'est nommé, `AgentExecutionBudget`), et
  l'allocation d'un enfant est ce qui restait à son lanceur quand il l'a démarré. Avec la valeur par
  défaut, une répartition de 4 depuis un même agent est refusée au 4e lancement : donner au run un
  `budget({ spawnedAgents: n })`. Un compte à l'échelle de la crew n'existe qu'avec un
  `crewBuilder().budget({...})` déclaré : les corps de premier niveau du run de la crew partagent alors
  ce seul budget.
- **Qui annule un enfant en arrière-plan.** La fin d'un `act` annule les enfants en arrière-plan
  démarrés pendant qu'il était l'`act` le plus interne. Un enfant démarré hors de tout `act` n'a pas de
  propriétaire : rien ne l'annule quand le corps se termine, et il continue jusqu'à sa fin ou jusqu'à
  l'annulation du run de la crew. Le jeton de chaque enfant est lié à celui du run, si bien que
  l'annulation du run (ou d'un run parent, qui l'atteint par ce jeton) atteint chaque enfant.
- **`crew.concurrency(n)`** borne le nombre d'enfants simultanés (4 par défaut, `n` >= 1). Le créneau
  est acquis avant le sémaphore par agent.

### Instances d'agents : `crew.instances`, `crew.send`, `crew.stop`

Chaque ticket d'arrière-plan et chaque appel à `spawn_agent` est une **instance d'agent** de sa crew.
Son identifiant (`a1`, `a2`, ...) vient d'un compteur unique de la crew, partagé par les tickets
d'arrière-plan et les appels à `spawn_agent` de tous les contextes de cette crew, dans l'ordre où ils
démarrent ; un `crew.send` reprend l'identifiant de l'instance qu'il exécute. Ce n'est pas l'`id` du
ticket, un nombre que chaque contexte de script compte de son côté à partir de 1. Les identifiants
ne sont visibles que du script : la réponse de l'outil `spawn_agent` ne change pas.

- **`crew.instances()`** liste des lignes `{ id, agent, state }` ; `state` vaut `running`,
  `completed`, `failed` ou `stopped`. `ctx.instanceId` est l'identifiant de l'instance dont le corps
  d'un enfant est l'exécution.
- **`crew.send(id, message)`** lance un `act` nu de plus sur le même agent (ses outils et son message
  système, un budget enfant neuf) amorcé par la transcription conservée de l'instance, ajoute le
  résultat à cette transcription et se résout avec le texte de la réponse. Il prend un permis de la
  porte de la crew, compte comme un spawn contre `MaxSpawnedAgents` et prend le sémaphore de l'agent.
  Un `send` sur un identifiant inconnu ou évincé, sur une instance en cours, ou pendant qu'un autre
  `send` du même identifiant s'exécute, est refusé. Au-delà du nombre d'enfants, il rejette avec
  `BudgetExhaustedError` (`dimension: "spawnedAgents"`) ; l'exécution continue.
- **`crew.stop(id)`** annule aussitôt une instance en cours et renvoie `true` (`false` pour un
  identifiant terminé ou inconnu). Le créneau de la porte est libéré quand l'`act` s'achève, après la
  fin des appels d'outils en vol. Un `crew.send` à l'instance arrêtée peut suivre aussitôt : il attend
  que le run arrêté ait rendu l'agent, et la fin du run arrêté ne change jamais l'état du run que
  l'envoi a lancé. Un envoi est refusé comme récursif (`RecursiveAgentInvocationError`) avant que
  l'instance ne change d'état quand le run vivant le plus récent du crew est du même agent : le runtime
  ne sait pas quel corps a appelé `crew.send`, si bien qu'un envoi depuis la racine pendant qu'une autre
  instance de cet agent tourne est refusé lui aussi.
- **Bornes** : `crew.maxInstances(n)` (32 par défaut) garde au plus `n`
  instances, en évinçant la plus ancienne terminée, jamais une instance en cours ; chaque
  transcription est plafonnée en nombre de messages et en nombre total de caractères, les plus anciens
  messages étant retirés d'abord ; une transcription que ces plafonds coupent ne garde aucune pensée
  signée, puisque ses messages gardés ne suivent plus ce après quoi cette pensée a été produite (#498). Un `act` échoué ou annulé ne stocke aucune transcription (la
  précédente reste) ; un `act` terminé par `{ interrupted: true }` stocke sa transcription sans le
  dernier tour d'assistant dont les appels d'outils n'ont pas de résultat.

### Mémoire durable d'agent : `ctx.memory.agent`

`ctx.memory.agent` (`store`, `get`, `search`, `delete`) survit à l'exécution quand l'hôte fournit un
`IScriptAgentMemoryStore` : le runner partagé (crews YAML et scripts déclaratifs sous `orkeon run`,
`orkeon-host`) et les commandes `*.cmd.ts` du REPL le font, avec un fichier JSON par projet et par agent sous `/workspace/.orkeon/agent-memory/<projet>/`. Une valeur stockée par l'agent
`a` est renvoyée à l'exécution suivante pour `a`, jamais pour `b` ; la clé est
`agent:<projet>:<nom de l'agent>`. Une écriture remplace tout le fichier sous un verrou par fichier et
restaure une sauvegarde si elle échoue ; une clé contenant un saut de ligne est refusée. Les hôtes sans
ce port (un script procédural sous `orkeon run`, l'assistant et le banc d'essai de Forge) gardent `ctx.memory.agent` en mémoire, le
temps de l'exécution.

## Coexistence avec YAML

La voie de configuration YAML reste supportée et inchangée. Les scripts et les crews
YAML peuvent partager la même application hôte : le DSL est l'une des surfaces
d'écriture parmi d'autres, pas un remplacement. L'outil `orkeon` publié exécute
**les deux** surfaces directement (`orkeon run crew.yaml` et `orkeon run crew.ork.ts`) :
un consommateur des packages publiés n'a besoin d'aucun runner à lui pour exécuter des crews YAML.

## Appels bloquants depuis les scripts

Jint exécute un script sur un seul thread : un appel hôte qui attend son
résultat bloque tout le script — et le REPL qui l'héberge — jusqu'à son retour.
Deux ponts CLI conservent délibérément ce contrat synchrone (bloquants par conception) :

- `ctx.services.get("script-host").runCrew(name, input?)` — exécute un crew et
  attend sa sortie. **Crews courts uniquement.** L'attente est bornée par un
  timeout configurable (`ScriptHostFacadeOptions.RunCrewTimeout`, section de
  config `Orkeon:Cli:ScriptHost`, défaut **10 minutes**) : à expiration, le
  script reçoit une `TimeoutException` claire, le run abandonné est annulé de
  manière coopérative, et le thread du REPL est toujours libéré (une boucle JS
  pure qui ignore l'annulation finit par être stoppée par l'`ExecutionTimeout`
  propre au bac à sable Jint).
- `ctx.services.get("commands").request(agent, intent, payload)` — bloque
  jusqu'à la réponse de l'agent ; la même consigne s'applique
  (voir [cli-ts-commands.md](../architecture/cli-ts-commands.md#dispatch-synchrone--request)).

La voie nominale pour le travail long est le cycle à ticket : `runCrewAsync(name, input?)`
(adossé à `CommandDispatchService.postWork`, même mécanisme que `commands.post`)
retourne un ticket immédiatement et livre le résumé du crew au callback
`completed(result, ctx)` d'un `defineAsyncCommand`.

`completed` peut être `async` (`(result, ctx) => void | Promise<void>` dans
`orkeon-cli.d.ts`). Quand il retourne une promesse, le drain l'attend avant de passer à la
complétion suivante ou à la commande suivante du script, la même règle qu'un `async dispatch` :
tout son corps, chaque `await` compris, s'y règle. Une lecture de l'hôte faite à chaque saut
(les règles de la session, `inspect`) voit donc ce que l'opérateur a changé entre deux sauts,
et un `runCrewAsync` fait après un `await` est chaîné à la commande comme un lancement fait
avant. Une promesse que le handler n'attend pas n'est pas attendue, et un lancement fait
depuis elle n'est pas chaîné. Un rejet ou une exception n'arrête pas le drain : la console
affiche `Error in completed('<name>'): <première ligne de la raison>`, le log de l'hôte garde
l'erreur entière, et le registre signale un échec de complétion pour l'instance
(`CommandInstanceRegistry.ReportCompletionFailure`, qui arrête un `orkeon-repl --replay` sur la
ligne qui l'a lancée). L'instance garde son propre état, et un crew lancé avant le rejet
s'exécute et se draine quand même.

```typescript
defineAsyncCommand({
  name: "step",
  description: "Run a crew, then the next one, saving the session at each hop.",
  dispatch: (args, ctx) => ({ ticket: ctx.services.get("script-host").runCrewAsync("plan") }),
  completed: async (result, ctx) => {
    // « session » : un service hôte de l'application dont save() rend une Task, ici une promesse
    const saved = await ctx.services.get("session").save();
    ctx.writeLine(`plan done, session saved to ${saved}`);
    ctx.services.get("script-host").runCrewAsync("implement", { plan: result.payload });
  },
});
```

## Modèle de threading

Un moteur Jint n'est pas lié à un thread, mais il n'a qu'un **seul draineur** : un thread à
la fois exécute les jobs de sa boucle d'événements, et un drain lancé depuis l'intérieur
d'un job ne peut pas pomper — il attendrait des jobs que seul le thread qu'il bloque pourrait
exécuter. Un appel CLR qui rentre dans le moteur du mauvais côté — après un `await`, ou en
drainant depuis un job — fait pendre un run de crew, expirer un graphe d'états ou planter des
appels `ctx.state.with` concurrents. Le runtime suit une règle, que les reproducteurs de
`tests/scripting/Orkeon.Scripting.Tests/Runtime/EngineThreadingContractTests.cs` fixent :

- **Toute boucle qui rappelle du code de script vit en JavaScript.** Le run de crew
  (`crew.run`, `crew.runAgent`, `crew.runStream`), le graphe d'états (`run`, `runStream`), la
  machine à états (`send`), `ctx.state.with`, la livraison des topics (`publish`, le `lock`
  de l'événement) et le côté script de `ctx.llm.act` sont des fonctions async — des
  générateurs async pour les flux, pour que `for await` fonctionne dessus — construites une
  fois depuis une fabrique JavaScript. Le CLR ne fournit que des aides synchrones (prendre
  l'instantané des agents, ouvrir une tentative, enregistrer un résultat) et des `Task` que
  la boucle attend (l'acquisition d'un sémaphore, un délai de retry, l'annulation du run).
  Chaque ligne de ces boucles s'exécute comme une réaction de promesse sur le thread qui
  draine, quel qu'il soit.
- **Un rappel CLR ne rentre jamais dans le moteur après un `await`.** Un délégué exposé au
  script peut rendre une valeur synchrone, une `Task` dont le résultat est une valeur CLR
  (Jint la règle sur la boucle), ou une promesse JS obtenue de manière synchrone. Il n'appelle
  jamais `Invoke`, `Evaluate`, `FromObject` ni `SetValue` depuis une continuation, et ne
  draine jamais depuis l'intérieur d'un job.
- **Une aide CLR signale un échec par un throw JavaScript.** `JsHostError` enveloppe
  l'exception dans une `Error` qui la porte sur `clr` (son nom de type sur `clrType`) : le
  `catch` et le `finally` du script s'exécutent, la boucle libère ce qu'elle tient, et le
  côté CLR retrouve l'exception typée depuis la valeur rejetée.
- **Le CLR ne pilote le moteur qu'à trois pompes racines**, chacune moteur au repos, sous le
  verrou par moteur, sur un seul thread pour toute l'évaluation — le préfixe synchrone et
  chaque job qui suit : `ScriptHost` pour le script lui-même, `JsCrew.RunAsync` pour le
  handoff `globalThis.crew` et pour les hôtes C#, `JsTool.CallAsync` pour un outil script
  appelé par l'orchestrateur. Depuis C#, `JsCrew.run`, `runAgent` et `runStream` sont les
  fonctions JS elles-mêmes (`JsValue`) ; `RunAsync` est l'entrée CLR, et elle refuse de
  démarrer depuis un rappel CLR que le script a invoqué — depuis un script, appelez
  `crew.run()`.
- **Les pompes du script et de la crew tournent sur un thread dédié, pas sur un worker du
  pool.** Une pompe bloque son thread jusqu'à ce que la promesse se règle : sur le pool, elle
  tiendrait un worker pendant tout le run et affamerait un pool plafonné. `ScriptHost.EvaluateAsync`
  et `JsCrew.RunAsync` démarrent la leur par `RootPump.Start`
  (`TaskCreationOptions.LongRunning | DenyChildAttach`) : un thread par script et par run de
  crew piloté depuis C#, sans borne sur leur nombre, libéré à la fin du run. `JsTool.CallAsync`
  fait exception et reste sur un worker du pool par `Task.Run` : un appel d'outil est court, et
  un thread dédié par appel coûtait 145 à 164 µs par démarrage pour environ 10 µs l'appel
  (médiane +1491 % contre un seuil de 1 %). La garde permanente `EngineThreadingGuardTests`
  nomme cette exemption (`IsJsToolTaskRunExemption` ; sa règle `task-run-around-pump` saute
  cette lambda) et refuse un `Task.Run` autour de toute autre pompe.
- **L'annulation est la seule borne d'une attente ; `ExecutionTimeout` borne l'exécution.**
  Aucun timeout de promesse ne subsiste dans le runtime : une pompe racine draine jusqu'à ce
  que sa promesse se règle ou que son jeton se déclenche. L'`ExecutionTimeout` du bac à sable
  (temps mural, `Orkeon:Scripting:Limits`) borne l'évaluation elle-même, un script entier ou un
  run entier piloté par le CLR (`MemoryLimitBytes` aussi). Son horloge s'arrête pendant que le contrôle des permissions décide d'un appel d'outil
  de `ctx.llm.act`, car un canal d'approbation peut attendre un opérateur ; celle du budget de
  temps mural de l'agent aussi. Un `RunAsync` annulé laisse à la boucle un court délai de grâce pour se dérouler —
  ses blocs `finally`, `onCrewError` — avant d'abandonner le run et de libérer ce que le CLR
  possède. Un run qu'un corps ouvre sans `signal` propre — `crew.runAgent`, le `run` d'une
  sous-crew — est l'enfant du run qui l'a ouvert : annulé avec lui, déroulé dans son
  déroulement. Le parent est la tentative ouverte la plus récente encore ouverte sur le
  moteur, exact en imbrication séquentielle et au mieux sous des runs entrelacés sur une même
  boucle d'événements ; `{ signal: ctx.signal }` est la forme explicite.
- **Les tests attendent un moteur sous une garde nommée.** Le runtime n'a aucun timeout de
  promesse : un test qui attend un moteur hériterait sinon des 10 secondes implicites de Jint. Il
  attend sous `HangGuards.EnginePromise` (2 minutes, `Orkeon.Tests.Shared.Timing`) : posée sur
  chaque lambda d'options `new Engine` d'un test, et, pour les moteurs que construisent la
  fabrique et `ScriptHost`, une fois par projet de tests par un `[ModuleInitializer]` sur
  `JsEngineFactory.PromiseTimeout` (interne). Le profil des commandes fixe
  `ScriptingLimitsOptions.PromiseTimeout` à l'infini, car l'hôte d'une commande attend avec
  `UnwrapIfPromiseAsync`, qui l'applique ; les autres moteurs du produit gardent le défaut de Jint. Le balayage `TestEngineHangGuardTests` échoue sur un moteur de test sans garde.

## Configuration et chaîne d'outils

Les limites de la sandbox sont lues dans `Orkeon:Scripting:Limits` (`ScriptingLimitsOptions`)
par la voie script d'`orkeon run`, le runner partagé et la forge :

| Clé | Défaut | Rôle |
|---|---|---|
| `MemoryLimitBytes` | `104857600` (100 Mo) | Plafond mémoire de Jint. Ce qu'un outil de l'hôte que le script appelle (`tools.*`, ou un appel d'outil fait par `ctx.llm.act`) alloue sur le thread du moteur est laissé de côté : seule l'exécution de l'outil est hors limite, pas le reste de `ctx.llm.act`. L'exclusion est fermée à toute sortie de l'appel d'outil (exception comprise), tient sur l'imbrication et sur `Reset()`, et appartient au fil qui l'a ouverte. `orkeon run --memory-limit-mb` le surcharge pour un script procédural ; `0` ou moins le désactive. |
| `RecursionLimit` | `64` | Profondeur d'appel JavaScript maximale. |
| `ExecutionTimeout` | `00:00:30` | Borne d'horloge d'une évaluation — un script entier, ou tout un run de crew piloté par le CLR ; les décisions du contrôle des permissions ne comptent pas. |

Les commandes `*.cmd.ts` du REPL ont leur propre profil, `Orkeon:Cli:ScriptCommands:Limits`
([Commandes CLI en TypeScript](./cli-ts-commands.md#appsettingsjson)).

La chaîne esbuild est lue dans `Orkeon:Scripting:Toolchain` (`ScriptingToolchainOptions`), par
chaque hôte qui transpile : `orkeon run`, le runner partagé, `orkeon doctor`, `orkeon forge` et
les commandes `*.cmd.ts` du REPL :

| Clé | Défaut | Rôle |
|---|---|---|
| `EsbuildPath` | — | Chemin absolu du binaire esbuild ; premier de l'ordre de recherche ci-dessous. |
| `EsbuildTimeout` | `00:00:30` | Borne d'horloge d'une transpilation ou d'un bundle esbuild. |
| `TypeCheck` | `Validate` | `Off`, `Validate` ou `Always` : quand `tsc` vérifie les types d'un `.ork.ts` ([ci-dessous](#vérification-des-types-dun-script)). |
| `TscPath` | — | Chemin absolu du binaire `tsc` ; renseigné, c'est le seul candidat. |
| `TypeCheckTimeout` | `00:01:00` | Borne d'horloge d'une vérification de types. |

esbuild est cherché, dans l'ordre : `Orkeon:Scripting:Toolchain:EsbuildPath`, la variable
d'environnement `ORKEON_ESBUILD_PATH`, un `esbuild-bin/esbuild[.exe]` à côté du binaire en cours
(ce que livrent les archives de release), le `tools/scripting-esbuild/node_modules/` du dépôt
(installé par le build d'`Orkeon.Scripting` avec `npm ci`, sauté avec
`-p:SkipScriptingNpmInstall=true` ; cherché jusqu'à huit dossiers parents depuis le répertoire de
travail et depuis le binaire), puis le `PATH`. Quand rien n'est trouvé, l'erreur liste chaque
endroit essayé ; `orkeon doctor` le signale dans la vérification `esbuild`.

**L'outil dotnet `orkeon` ne livre pas esbuild.** Son paquet ne porte aucun `esbuild-bin/` :
après `dotnet tool install -g Orkeon.Scripting.Cli`, un script `.ork.ts` ne tourne qu'une fois
esbuild présent sur la machine — `npm install -g esbuild` (il arrive sur le `PATH`), ou un
binaire désigné par `ORKEON_ESBUILD_PATH` ou `EsbuildPath`. Rien n'est téléchargé au premier
lancement. Les crews YAML n'en ont jamais besoin. Le paquet NuGet `Orkeon.Scripting`, qui exécute
un crew dans le processus d'une application .NET
([Hosting — exécuter un crew dans le processus](../reference/hosting.md#exécuter-un-crew-dans-le-processus)),
ne le livre pas non plus et le trouve de la même façon.

Un script peut commencer par `/// <reference orkeon-script="1.0" />`, ou par
`// @orkeon-script 1.0`, la forme que `tsc` accepte : il rejette la forme référence (TS1084) puis
saute sa passe sémantique, si bien qu'un projet qui vérifie les types de ses scripts emploie le
commentaire de ligne, que génère `orkeon forge`. La directive est facultative ; présente, une
version que le runtime ne prend pas en charge (seule `1.0` aujourd'hui) fait échouer le run avec
`ScriptVersionMismatchError` avant toute exécution. Un script qui porte les deux formes est lu par
sa forme référence.

## Vérification des types d'un script

esbuild retire les types et ne signale que la syntaxe. `orkeon run --validate` sur un `.ork.ts`
lance donc d'abord le compilateur
TypeScript (après la connexion des serveurs MCP, avant le chargement du crew) contre le roll-up
`orkeon.d.ts` que ce build embarque, `test.d.ts` compris. `Orkeon:Scripting:Toolchain:TypeCheck`
choisit le moment : `Off` jamais, `Validate` (défaut) dans `--validate`, `Always` dans `--validate`
et avant chaque exécution.

Une erreur de type imprime `VALIDATION FAILED: type errors` (`ERROR: type errors` avant une
exécution), puis une ligne par erreur, `<chemin virtuel>:ligne:col TSxxxx message`, et sort en `1`
(`2` avant une exécution). Les chemins sont ceux du VFS (`/script/main.ork.ts`,
`/script/lib/helper.ts`) : le compilateur est un processus externe qui lit et imprime des chemins
physiques, il travaille donc sur une copie de travail dont les chemins sont remappés avant tout
affichage. La copie (du script et de chaque module local qu'il importe) blanchit les lignes
`/// <reference orkeon-script=… />` et `/// <reference path=… />` (`tsc` rejette les premières avec
TS1084 puis saute sa passe sémantique) sans déplacer une ligne, et les imports relatifs d'un script se
résolvent toujours. Le dossier de travail est écrit par le framework lui-même, hors du VFS, puis
supprimé.

Un module peut garder `/// <reference path="…/.orkeon/orkeon.d.ts" />` pour son éditeur : cette
copie, écrite par `orkeon typings`, serait sinon vérifiée à côté du roll-up embarqué et chaque
identifiant serait signalé deux fois (TS6200 avant tsc 7 ; à partir de tsc 7, un TS2300, TS2451 ou
TS2374 par identifiant). Une copie identique au roll-up de ce build (fins de ligne mises à part) le
remplace ; une copie qui diffère échoue avec une ligne sur la copie,
``TS6200 this copy of the Orkeon typings is not the one this build ships …: regenerate it with
`orkeon typings` ``.

`tsc` est cherché comme esbuild : `Orkeon:Scripting:Toolchain:TscPath` (seul candidat quand il est
renseigné), puis `tools/scripting-typecheck/node_modules/.bin/` d'un checkout (à amorcer avec
`npm --prefix tools/scripting-typecheck install --prefer-offline`), puis `PATH`
(`npm install -g typescript`). Rien n'est téléchargé. Sans compilateur, `Validate` imprime
`WARNING: type check skipped: …` et valide le reste ; `Always` échoue avec
`VALIDATION FAILED: type check unavailable`. Un `tsc` qui meurt sans diagnostic (crash, signal, code de sortie non nul) échoue en `type check failed (exit N)`, jamais en « aucune erreur ». `orkeon doctor` le rapporte comme la vérification `tsc` : un compilateur absent est `ok` sous `Off` et `Validate`, où il est optionnel, et `fail` sous `Always` ; un `TscPath` configuré qui n'existe pas est `ok` sous `Off` (inutilisé), `warn` sous `Validate` et `fail` sous `Always` ; un `tsc` qui ne répond pas à `--version` est `ok` sous `Off` et `warn` sinon.

## Limites V1

- `agentBuilder().concurrency(N)` plafonné à 1 (mutex). Le sémaphore à N détenteurs est prévu en V1.5.
- Les locks n'ont pas de timeout. `LockTimeoutError` est prévu en V1.5.
- Le streaming via `ctx.llm.stream` est **par token** dès que le provider est un
  `IStreamingLlmProvider` (les 16 providers livrés le sont) ; le chunk unique en
  texte plein n'est que le repli d'un provider custom non-streaming.
- `ctx.llm.embed` renvoie un vecteur stub ; l'intégration avec de vrais embedders est
  un chantier ultérieur.
- La composabilité hiérarchique FSM/Graph (sub-states, sub-graphs) est prévue en V1.5.
- Les événements sont uniquement en mémoire (pas de persistance Redis/NATS).

## Référence

Cette page dit ce qu'est le DSL et où il se situe ; les typings disent ce qu'il expose. La
surface des crews est `orkeon.d.ts` — les `Typings/*.d.ts` ci-dessus concaténés
(`errors.d.ts` d'abord, les autres par ordre alphabétique) par le build
d'`Orkeon.Scripting`, qui l'embarque dans l'assembly et l'écrit aussi dans
`src/scripting/Orkeon.Scripting/bin/<configuration>/net10.0/dist/orkeon.d.ts`.
`orkeon-cli.d.ts` est un autre fichier pour une autre surface : les commandes `*.cmd.ts`
documentées dans [cli-ts-commands.md](../architecture/cli-ts-commands.md).

Les deux sont livrés dans l'outil `orkeon`. `orkeon typings` les écrit dans `./.orkeon/` (ou
`--out <dossier>`), en écrasant ce qui s'y trouve — relancez-le après une mise à jour de
l'outil, pour que l'éditeur lise la surface du runtime qui exécutera les scripts
([référence du CLI](../reference/cli.md#orkeon-typings)).
