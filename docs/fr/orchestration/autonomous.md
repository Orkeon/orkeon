> 🇬🇧 [English version](../../orchestration/autonomous.md)

> **Voir aussi** : [Guide comparatif ProcessTypes](./process-types.md) · [Schéma YAML](../architecture/yaml-schema.md) · [Retour à l'index](../INDEX.md)

# Orchestration agentique autonome

## Vue d'ensemble

Orkeon fournit un mode d'orchestration autonome (`ProcessType.Autonomous`) : pour chaque tâche, un LLM manager choisit l'agent qui la réclame ; quand cet agent échoue et autorise la délégation, la tâche est confiée à un pair via un canal agent-à-agent. Toute l'exécution est contrainte par un `AgentExecutionBudget` multi-dimensionnel qui garantit la terminaison.

> **API expérimentale.** Les types du budget, `IAgentChannel` et ses records, `AutonomousProcessStrategy` et `SpawnAgentTool` portent `[Experimental("ORKEXP002")]` : le code qui les utilise doit acquitter le diagnostic (voir les [API expérimentales](../reference/experimental-apis.md)). Exécuter une crew YAML en `process: autonomous` ne demande rien.

Contrairement au mode Sequential, où l'ordre déclaré et l'`agent:` de la tâche décident, le mode Autonomous laisse le LLM manager décider qui fait quoi, et donne à une tâche échouée une deuxième chance auprès d'un pair. L'orchestrateur fait respecter le budget et collecte les résultats.

### Positionnement par rapport aux autres stratégies

| Stratégie | Décision de routage | Délégation | Spawn dynamique | Budget multi-dimensionnel | Communication A2A |
|-----------|--------------------|-----------------------|-----------------|------------------------|--------------------|
| Sequential | Agent déclaré, sinon sélecteur | Via `delegate_work_to_coworker` (agents avec `allowDelegation`) | Non | Non | Non |
| Hierarchical | LLM manager | Non (revue du manager à la place) | Non | Non | Non |
| Graph | Agent déclaré, sinon sélecteur | Via `delegate_work_to_coworker` | Non | Non (circuit breaker) | Non |
| **Autonomous** | **LLM manager** | **Sur échec, vers un pair (profondeur bornée)** | **Via `SpawnAgentTool` (enregistré par l'hôte)** | **Oui (5 dimensions)** | **Requête/Réponse** |

## Architecture

### Couche Domain — Budget d'exécution

| Classe | Fichier | Rôle |
|--------|---------|------|
| `AgentExecutionBudget` | `Autonomous/AgentExecutionBudget.cs` | Budget multi-dimensionnel : appels d'outils, profondeur de délégation, durée, tokens, spawns |
| `BudgetSnapshot` | `Autonomous/AgentExecutionBudget.cs` | Instantané immuable pour les logs et la télémétrie |
| `BudgetExhaustedException` | `Autonomous/AgentExecutionBudget.cs` | Exception typée avec `BudgetDimension` (ToolCalls, DelegationDepth, WallTime, Tokens, SpawnedAgents) |
| `BudgetDimension` | `Autonomous/AgentExecutionBudget.cs` | Enum des 5 dimensions du budget |

Les limites sont en `init` uniquement ; les compteurs sont thread-safe (`Interlocked`). Chaque appel `Record*` (`RecordToolCall`, `RecordDelegation`, `RecordSpawn`, `RecordTokens(n)`) vérifie la durée, incrémente son compteur et lève `BudgetExhaustedException` quand le compteur dépasse sa limite. `ThrowIfExhausted()` est la vérification préalable qui ne consomme rien, `AssertWallTime()` ne vérifie que l'horloge, et `IsExhausted` indique si une dimension est épuisée. Contrairement à `IsExhausted`, `ThrowIfExhausted()` laisse de côté le nombre d'enfants : un `MaxSpawnedAgents` épuisé refuse seulement le `RecordSpawn` suivant, et un lancement refusé n'est pas compté. L'horloge est injectable (`TimeProvider`) pour les tests. `PauseWallClock()` arrête l'horloge murale jusqu'à ce que la poignée qu'elle rend soit libérée (les pauses s'imbriquent) : `ctx.llm.act` en tient une pendant que le contrôle des permissions attend la réponse d'un opérateur, si bien qu'une approbation qui prend des minutes ne met pas fin à un agent dont le propre run reste sous `MaxWallTime`.

### Couche Domain — ProcessType

`ProcessType.Autonomous` est un membre du value object, et `IProcessStrategy` a un point d'entrée dédié :

```csharp
Task<CrewOutput> ExecuteAutonomousAsync(
    Crew crew,
    AgentExecutionBudget budget,
    IReadOnlyDictionary<string, string>? inputVariables = null,
    CancellationToken cancellationToken = default);
```

### Couche Application — Communication A2A

| Classe | Fichier | Rôle |
|--------|---------|------|
| `IAgentChannel` | `Interfaces/Services/IAgentChannel.cs` | Canal requête/réponse bidirectionnel entre agents |
| `AgentChannelRequest` | `Interfaces/Services/IAgentChannel.cs` | Requête avec ID de corrélation, intention, charge utile, métadonnées optionnelles (`Create(from, to, intent, payload)`) |
| `AgentChannelResponse` | `Interfaces/Services/IAgentChannel.cs` | Réponse corrélée (`Ok(...)` / `Fail(...)`) avec succès/erreur |
| `NullMemoryScope` | `Context/NullMemoryScope.cs` | Singleton no-op pour les contextes sans mémoire |

`IAgentChannel` offre trois opérations :

- **RequestAsync** : requête/réponse avec un timeout (30 s par défaut) ; une cible qui ne répond pas à temps lève `TimeoutException`, une cible sans handler enregistré reçoit une réponse en échec
- **RegisterHandler** : enregistrement d'un handler par agent (renvoie un `IDisposable` qui le désenregistre)
- **BroadcastAsync** : notification aux autres agents d'une crew, sans réponse attendue ; `InMemoryAgentChannel` atteint les agents enregistrés via `RegisterCrewMember(crewId, agentId)`

### Couche Infrastructure — Stratégie autonome

| Classe | Fichier | Rôle |
|--------|---------|------|
| `AutonomousProcessStrategy` | `Crew/Strategies/AutonomousProcessStrategy.cs` | Implémente `IProcessStrategy.ExecuteAutonomousAsync` |
| `InMemoryAgentChannel` | `Communication/InMemoryAgentChannel.cs` | Implémentation in-process du canal A2A (lock-free, `ConcurrentDictionary`), enregistrée comme `IAgentChannel` scoped |
| `SpawnAgentTool` | `Tools/SpawnAgentTool.cs` | Outil qui permet à un agent de créer un sous-agent |
| `DelegateWorkTool` | `Tools/DelegateWorkTool.cs` | Accepte un `AgentExecutionBudget` optionnel et appelle `RecordDelegation()` avant chaque délégation |

### Branchement

| Endroit | Rôle |
|--------|-------------|
| `ProcessStrategyFactory` | `"Autonomous"` → `AutonomousProcessStrategy` |
| `SequentialCrewOrchestrator` | Dirige `"Autonomous"` vers `ExecuteAutonomousAsync` avec le budget de la crew (`crew.Budget.ToExecutionBudget()`) |
| `AddOrkeonInfrastructure()` | Enregistre `AutonomousProcessStrategy` et `IAgentChannel` → `InMemoryAgentChannel` (scoped) |

## Flux d'exécution

```
                    ┌──────────────────────────────────────────────────┐
                    │         AutonomousProcessStrategy                │
                    │                                                  │
  tâches de la      │  enregistrer chaque agent sur l'IAgentChannel    │
  crew (ordre des   │  pour chaque tâche :                             │
  dépendances)      │    0. budget.AssertWallTime()                    │
                    │    1. manager.AssignTaskAsync (LLM) → agent      │
                    │    2. budget.RecordToolCall()                    │
                    │    3. ExecuteTaskAsync(agent, tâche)             │
                    │    4. échec + AllowDelegation + profondeur + pair│
                    │       ├─ budget.RecordDelegation()               │
                    │       ├─ channel.RequestAsync("delegate",        │
                    │       │    premier autre agent, timeout 2 min)   │
                    │       └─ le pair exécute sous un budget enfant   │
                    │    5. BudgetExhausted dans la tâche → sortie     │
                    │       partielle « [BUDGET EXHAUSTED] … », arrêt  │
                    │  BudgetExhausted entre deux tâches → arrêt       │
                    └──────────────────────────────────────────────────┘
```

Les détails qui comptent pour dimensionner un run :

- **L'assignation** passe par `IManagerAgent` (`LlmBasedManager`), qui appelle le LLM manager de la crew, résolu une fois par run comme en mode Hierarchical : le fournisseur que pose `CrewBuilder.WithManagerLlm` (C#), sinon le profil par défaut de l'hôte — une crew autonome n'a pas d'agent manager : `managerAgent:` (`.manager(agent)` en `.ork.ts`, `.WithManager(agent)` en C#) est refusé au chargement ou à la construction de la crew. L'`agent:` d'une tâche n'est pas consulté. Une erreur du LLM retombe sur le premier agent.
- **Appels d'outils** : la stratégie enregistre **un** `RecordToolCall()` par tâche distribuée (l'assignation) ; les appels d'outils de l'agent dans sa boucle ne sont pas imputés au budget. `MaxToolCalls` borne donc le nombre de tâches tentées.
- **Profondeur de délégation** : `RecordDelegation()` incrémente un compteur commun à la crew qui n'est jamais décrémenté, si bien que `MaxDelegationDepth` se comporte comme le nombre de délégations permises dans le run. Le délégué est le **premier autre agent** dans l'ordre de la crew ; il reprend la tâche elle-même — son plan aussi, quand la crew planifie —, dans le contexte de la tentative échouée, dérivé de lui : l'id et la portée mémoire de la crew, les variables d'entrée du run et les sorties déjà produites, plus `delegation_context` et `autonomous_child_budget_snapshot`. Il rappelle la mémoire de la crew comme toute exécution qui répond à une tâche, sa sortie — quand elle réussit — est le résultat de la tâche, rangée une fois sous le pair avec `memory: true`, et il ne délègue pas plus loin. L'agent qui a échoué fait échouer la tâche (`AgentFailedTaskEvent`), la tâche est assignée au pair, et se termine sous lui ([Événements](../architecture/domain-events.md)).
- **Tokens** : `MaxTokensConsumed` couvre tout le run. Les tokens d'une exécution directe sont imputés au budget de la crew à son retour, ceux d'une tentative échouée compris ; ceux d'une exécution déléguée une fois sur chaque budget de la chaîne de l'enfant et de celle de la crew (`RecordChildTokens`) : un budget commun aux deux chaînes est compté une fois, si bien que chaque token compte une fois par budget. Un travail dont les tokens dépassent le budget, direct ou délégué, garde sa sortie : la tâche est consignée avec elle, puis le run s'arrête sur le budget comme pour tout autre épuisement. Une tentative directe échouée qui a épuisé le budget n'est pas confiée à un pair. Le refus se lit `Token budget exhausted: <sum> tokens sent and received over <n> calls (limit <limit>)`.
- **Résultat** : la sortie de la crew concatène les sorties des tâches. Une tâche en échec — directement, sans pair à qui déléguer, ou déléguée à un pair qui échoue aussi — **fait échouer la crew**, et les tâches qui en dépendent sont sautées sans être réclamées. Un budget épuisé fait aussi échouer la crew, son erreur commençant par `Execution budget exhausted: <dimension>` et nommant chaque tâche qu'il n'a pas atteinte ; `ICrewExecutionHook` reçoit `Failed` avec cette raison (`Canceled` reste réservé à une vraie annulation). `orkeon run` sort en 2 dans les deux cas.

## Budget multi-dimensionnel

Le budget contrôle 5 dimensions indépendantes. Chaque dimension a un compteur thread-safe et une limite. L'épuisement de n'importe quelle dimension lève `BudgetExhaustedException`.

| Dimension | Default | Strict | Permissive | Description |
|-----------|--------|--------|------------|-------------|
| MaxToolCalls | 15 | 8 | 50 | Nombre maximal d'appels d'outils |
| MaxDelegationDepth | 2 | 1 | 4 | Profondeur de délégation maximale (A→B→C = 2) |
| MaxWallTime | 5 min | 2 min | 15 min | Durée maximale (temps réel) |
| MaxTokensConsumed | 16 000 | 8 000 | 64 000 | Somme courante des tokens (prompt + complétion de chaque appel compté) |
| MaxSpawnedAgents | 3 | 1 | 10 | Nombre maximal de sous-agents créés |

`AgentExecutionBudget` a une sixième limite, `MaxContextTokens` (défaut `int.MaxValue`, sans limite) : les tokens comptés en ne comptant le contexte qu'une fois, rapportés sous la dimension `Tokens` (`BudgetDimension` garde ses 5 membres) et propagés aux budgets enfants. Elle se fixe par la clé `contextTokens` d'un budget `.ork.ts` — le `crewBuilder().budget(...)` procédural et l'option `budget` de `crew.runAgent` / `ctx.delegate` ([DSL de script](../reference/scripting-dsl.md)) ; le `budget:` YAML de la crew n'a pas cette clé, et le budget `.ork.ts` d'une crew autonome la refuse.

### Presets

```csharp
#pragma warning disable ORKEXP002
// Production : limites conservatrices
var strict = AgentExecutionBudget.Strict;

// Développement : limites larges
var permissive = AgentExecutionBudget.Permissive;

// Personnalisé
var custom = new AgentExecutionBudget
{
    MaxToolCalls = 20,
    MaxDelegationDepth = 3,
    MaxWallTime = TimeSpan.FromMinutes(10),
    MaxTokensConsumed = 32_000,
    MaxSpawnedAgents = 5
};

// Un budget construit en code plutôt que celui de la crew : appeler la stratégie directement
var strategy = serviceProvider.GetRequiredService<AutonomousProcessStrategy>();
var output = await strategy.ExecuteAutonomousAsync(crew, custom, inputVariables: null, ct);
#pragma warning restore ORKEXP002
```

`KickoffAsync` ne prend pas de budget : une crew exécutée via `ICrewOrchestrationService` (le runner, l'hôte) dépense son propre budget — `budget:` en YAML ([schéma](../architecture/yaml-schema.md)), `crewBuilder().budget({...})` en `.ork.ts`, `CrewBuilder.Budget(new CrewBudget { ... })` en C#. Une crew qui n'en fixe aucun tourne sans plafond de tokens ni de temps mural, sous les limites structurelles de 50 tâches distribuées, 4 délégations et 10 spawns (`CrewBudget.DefaultToolCalls`, `DefaultDelegationDepth`, `DefaultSpawnedAgents`) : tokens et durée ne sont bornés que si l'auteur le demande, si bien qu'une crew ordinaire n'est jamais écourtée par un chiffre qu'elle n'a pas choisi. Une clé omise prend le même défaut. Un budget donné à une crew d'un autre process est refusé au chargement ou à la construction de la crew, comme une limite inférieure à 1. Appeler `ExecuteAutonomousAsync` directement contourne ce que l'orchestrateur ajoute autour d'un run (planification, checkpointing, transitions d'état de la crew).

### Budgets enfants

Quand la stratégie délègue, ou que `SpawnAgentTool` crée un agent, le sous-agent reçoit un budget enfant dérivé :

```csharp
var childBudget = parentBudget.CreateChildBudget();
// La chaîne : le parent et chaque budget qu'il impute (ChargedTo), de proche en proche.
// MaxToolCalls       = sans plafond si aucun budget de la chaîne ne le plafonne, sinon max(1, min sur la chaîne de Max - Current)
// MaxTokensConsumed  = de même, plancher 100
// MaxContextTokens   = de même, plancher 100
// MaxSpawnedAgents   = de même, plancher 0
// MaxWallTime        = sans plafond si aucun budget de la chaîne ne le plafonne, sinon min sur la chaîne de MaxWallTime - Elapsed (sans plancher)
// MaxDelegationDepth = max(0, parent.Max - parent.Current - 1)   (le parent seul)
```

Une dimension qu'aucun budget de la chaîne ne plafonne (`int.MaxValue`, ou `TimeSpan.MaxValue` pour le temps mural) reste sans plafond pour l'enfant, quoi qu'on y ait déjà dépensé : une crew sans `tokens` ne donne à ses enfants aucun plafond de tokens.

Un budget enfant est une copie indépendante de l'allocation **restante** du parent, avec ses propres compteurs : deux enfants dérivés l'un après l'autre reçoivent chacun la totalité du reste. Le plafond du parent n'est tenu que là où la consommation lui est aussi imputée — les tokens d'une exécution déléguée, et chaque spawn. Un budget peut aussi en imputer un autre (`ChargedTo`, posé par l'option `charge: "crew"` du [DSL de script](../reference/scripting-dsl.md)) : chaque appel d'outil, token et spawn qu'il enregistre l'est aussi sur celui-là, `CreateChildBudget()` transmet cette imputation à l'enfant (il n'impute pas le parent lui-même), et `IsExhausted` est vrai quand le budget lui-même ou celui qu'il impute est épuisé.

## Communication A2A (IAgentChannel)

Le canal bidirectionnel permet aux agents de communiquer en mode requête/réponse :

```csharp
// L'agent A demande une clarification à l'agent B
var request = AgentChannelRequest.Create(
    from: agentA.Id,
    to: agentB.Id,
    intent: "clarify",
    payload: "Quel format de données pour le rapport ?");

var response = await channel.RequestAsync(request, timeout: TimeSpan.FromSeconds(30));

if (response.Success)
    Console.WriteLine($"Réponse : {response.Payload}");
```

### Intentions

L'intention est une chaîne libre. Dans un run autonome, le handler que chaque agent enregistre comprend :

| Intention | Traitement |
|--------|-------------|
| `delegate` | Exécute la charge utile comme une tâche sous un budget enfant et renvoie sa sortie (ou `Budget exhausted: …`) |
| toute autre (`clarify`, …) | Accusé de réception : `Agent <role> acknowledges: <intent>` |
| `broadcast` | L'intention que `BroadcastAsync` appose sur ses notifications |

L'implémentation `InMemoryAgentChannel` est in-process et lock-free. Pour un déploiement multi-hôtes, implémentez `IAgentChannel` avec Redis Streams ou un broker de messages.

## SpawnAgentTool — Auto-création d'agents

Un outil (`spawn_agent`) qui permet à un agent de créer à la volée un sous-agent spécialisé.
La classe est livrée dans `Orkeon.Infrastructure` mais **ni la stratégie ni aucune racine de
composition livrée ne la fournit** : son constructeur prend l'id de l'agent parent, l'id de
la crew, l'`AgentExecutionBudget` qu'il fait respecter et un `IAgentFactory` (plus, pour un
spawn synchrone, un `IAgentExecutionService`), si bien qu'un hôte qui veut l'auto-création en
construit un par agent et l'ajoute à cet agent — voir l'[inventaire des outils](../tools/inventory.md).
Le budget qu'il fait respecter est celui que l'hôte lui remet, pas le budget du run.

```csharp
// Le LLM de l'agent génère cet appel d'outil :
{
    "tool": "spawn_agent",
    "parameters": {
        "role": "data_analyst",
        "goal": "Analyser les tendances des ventes du T4",
        "task": "Produire un rapport CSV des ventes par région",
        "wait_for_result": true,
        "allow_delegation": false
    }
}
```

Sous la porte de permissions, `spawn_agent` est une édition : un mode comme `plan` le refuse, sauf pour un agent que sa crew a déclaré en lecture seule (`agentBuilder().readOnly()`, [DSL de script](../reference/scripting-dsl.md)) : ce lancement déclare une lecture et passe en `plan`, et les acts de l'enfant restent en `plan`. Plusieurs appels `spawn_agent` d'un même message du modèle s'exécutent toujours l'un après l'autre.

`role`, `goal` et `task` sont obligatoires ; `backstory`, `allow_delegation` et `wait_for_result` sont facultatifs. Chaque spawn appelle `RecordSpawn()` sur le budget (un budget épuisé refuse l'appel). L'agent créé l'est avec `MaxIterations = 5` et un budget enfant (transmis dans les métadonnées de la demande de spawn et dans le contexte d'exécution). Avec `wait_for_result: true` (le défaut), l'outil exécute la tâche et renvoie sa sortie ; `false` se contente de créer l'agent.

## Observabilité

### Métadonnées de sortie

Le `CrewOutput` en mode Autonomous inclut des métadonnées de budget, à côté de la télémétrie de tokens :

```json
{
    "process_type": "autonomous",
    "agent_count": 3,
    "budget_tool_calls": "12/50",
    "budget_delegation_depth": "1/4",
    "budget_tokens": "9200/64000",
    "budget_spawned": "0/10",
    "budget_exhausted": false
}
```

### BudgetSnapshot

`budget.ToSnapshot()` renvoie à tout moment un `BudgetSnapshot` immuable (`ToolCalls`/`MaxToolCalls`, `DelegationDepth`/`MaxDelegationDepth`, `TokensConsumed`/`MaxTokensConsumed`, `SpawnedAgents`/`MaxSpawnedAgents`, `Elapsed`/`MaxWallTime`, `IsExhausted`), journalisable et sérialisable. `Charged` porte l'instantané du budget que celui-ci impute (`ChargedTo`), et `IsExhausted` est aussi vrai quand ce dernier est épuisé, même si chaque dimension de cet instantané est sous sa limite.

### Journalisation structurée

Tous les événements clés sont journalisés via `LoggerMessage` :

- `Starting autonomous execution for crew {CrewId} (budget: {MaxToolCalls} tool calls, depth {MaxDepth})`
- `Agent {AgentId} claimed task {TaskId}: {Reason}`
- `Delegation: {From} → {To} for task {TaskId} (depth: {Depth})`
- `Task {TaskId} completed (success: {Success}, budget: {Snapshot})`
- `Budget exhausted for crew {CrewId}: dimension={Dimension}, {Message}`
- `Autonomous execution completed for crew {CrewId} in {Duration} (tool calls: {ToolCalls}, delegation depth: {Depth})`
- `SpawnAgentTool` journalise chaque spawn (parent, id de l'enfant, rôle) et la fin d'un spawn synchrone

Comme tous les modes, la stratégie rend aussi compte via `ICrewExecutionHook` : le démarrage d'une tâche quand un agent la réclame, les fins de tâches et l'issue de la crew quand le run se termine.

## Configuration YAML

```yaml
# Racine plate — pas d'enveloppe crew: ; agents: est un mapping indexé par id d'agent.
name: research-team
process: autonomous        # ← active le mode autonome
goal: "Produire un rapport de recherche complet"

agents:
  researcher:
    role: Researcher
    goal: "Trouver des sources fiables"
    allowDelegation: true   # une tâche échouée de cet agent est confiée à un pair
    tools: [web_search]

  analyst:
    role: Analyst
    goal: "Analyser et synthétiser les données"
    allowDelegation: true
    tools: [json_tool, csv_reader]

  writer:
    role: Writer
    goal: "Rédiger le rapport final"
    allowDelegation: false
```

`spawn_agent` n'est pas listé : le loader YAML résout les noms d'outils dans le registre d'outils, où aucun `SpawnAgentTool` n'est enregistré par défaut (un nom inconnu est ignoré avec un avertissement, ou fait échouer le chargement en mode strict des outils).

> **Note** : le budget de la crew est `budget:` en YAML (`tokens`, `wallTimeSeconds`, `toolCalls`, `delegationDepth`, `spawnedAgents`) ; dans le DSL de scripting, `crewBuilder().budget({...})` le fixe dans les deux formes — la forme déclarative d'une crew `process("autonomous")`, la forme procédurale (`await crew.run()`) — et la forme déclarative d'un autre process le refuse, comme le YAML, ainsi qu'une limite inférieure à 1. Une clé omise n'est pas plafonnée dans la forme procédurale, hors les défauts structurels du nombre de spawns et de la profondeur de délégation ([`ctx` — le contexte d'agent](../reference/scripting-dsl.md#ctx--le-contexte-dagent), les clés de `budget`), et prend le défaut de `CrewBudget` dans la forme déclarative (le paragraphe `KickoffAsync` sous [Presets](#presets)) : aucune des deux ne suit les presets.

> **Délégation** : la stratégie autonome délègue via l'`IAgentChannel` ; il n'existe pas de service de délégation de tâches.

## Complémentarité avec les autres modes

| Besoin | Mode recommandé |
|--------|----------------|
| Pipeline linéaire, déterminisme maximal | Sequential |
| Manager centralisé, revue qualité | Hierarchical |
| Tâches indépendantes, parallélisme | Parallel |
| Relance de tâches instables, run borné | Graph |
| **Assignation pilotée par LLM, deuxième chance auprès d'un pair, run borné par un budget** | **Autonomous** |

Le mode Autonomous est le moins déterministe. Pour les charges de production sensibles, préférez Sequential ou Hierarchical et réservez Autonomous aux cas où laisser le manager distribuer le travail apporte plus que le coût du non-déterminisme (recherche exploratoire, écriture créative, résolution de problèmes multi-domaines complexes).

## Tests

| Fichier de test | Couverture |
|-----------------|-----------|
| `Orkeon.Infrastructure.Tests/Strategies/CovAutonomous_AutonomousProcessStrategyTests.cs` | Points d'entrée, repli d'assignation, délégation via le canal, épuisement des appels d'outils et de la durée, télémétrie de tokens, handlers du canal |
| `Orkeon.Domain.Tests/Autonomous/AgentExecutionBudgetTimeProviderTests.cs` | Budget de durée avec une horloge contrôlable |
| `Orkeon.Infrastructure.Tests/Communication/CovStubs_InMemoryAgentChannelTests.cs` | Requête/réponse, timeout, handler absent, broadcast |
| `Orkeon.Infrastructure.Tests/Tools/SpawnAgentTool/SpawnAgentToolTests.cs` | Spawn imputé au budget parent, propagation du budget enfant (métadonnées, variables de contexte), décompte des tokens |
| `Orkeon.Infrastructure.Tests/Orchestration/CovAutonomous_SequentialCrewOrchestratorTests.cs` | Aiguillage des six modes (Autonomous sous le budget de la crew, sans plafond quand elle n'en fixe aucun) |

---

> **Voir aussi** : [Guide comparatif ProcessTypes](./process-types.md) · [Orchestration Graph](./graph.md) · [Schéma YAML](../architecture/yaml-schema.md) · [Retour à l'index](../INDEX.md)
