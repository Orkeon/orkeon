> 🇬🇧 [English version](../../guides/write-a-crew-in-typescript.md)

# Écrire une crew en TypeScript

Les crews Orkeon sont d'ordinaire montrées en YAML. Elles peuvent aussi s'**écrire en
TypeScript**, dans un fichier nommé `something.ork.ts`, et cette surface est plus large que
celle du YAML : les agents peuvent porter du vrai code, les outils s'écrivent sur place, et un
corps peut piloter sa propre boucle LLM ⇄ outils.

Ce guide va d'un agent unique à une crew de trois agents avec un graphe de dépendances et un
fichier en sortie. Toutes les commandes ci-dessous tournent depuis un clone **sans clé d'API**
— le runtime retombe sur un fournisseur d'écho quand aucun n'est configuré.

Si vous voulez des signatures plutôt qu'un récit, allez à la
[Référence du DSL de scripting](../reference/scripting-dsl.md).

## Trente secondes

```bash
dotnet run --project src/scripting/Orkeon.Scripting.Cli -- \
    run examples/scripting/01-hello-world.ork.ts
```

Sans sa ligne de version ni son commentaire, ce fichier donne :

```ts
const greeter = agentBuilder()
    .name("Greeter").role("Greeter").goal("Greet the user")
    .body((input, ctx) => "Hello from Orkeon Scripting!")
    .build();

const crew = crewBuilder().name("greeting-crew").withAgent(greeter).build();

globalThis.result = await crew.run();
```

Trois choses y sont déjà vraies et méritent d'être nommées. `agentBuilder()`, `crewBuilder()`
et consorts sont des **globales** — il n'y a rien à importer. Le `.body()` est l'agent : ici
il rend une chaîne et aucun modèle n'est appelé. Et la dernière ligne, `await crew.run()`,
n'est pas un détail de style : elle sélectionne le moteur. Son affectation à
`globalThis.result` est ce qu'affiche `orkeon run` — l'`output` du run et une entrée par agent
sous `tasks` ; sans elle, `{"result": null}`.

## La chose à comprendre d'abord : il y a deux formes

Un fichier `.ork.ts` est confié à l'un de **deux moteurs différents**, et le fichier choisit
lequel par sa façon de finir. `orkeon run` lit votre source à la recherche d'une affectation
à `globalThis.crew`.

| | **Procédurale** | **Déclarative** |
|---|---|---|
| le fichier finit par | `await crew.run()` | `globalThis.crew = crew` |
| exécute les `.body()` | oui, un par agent | **non** |
| honore `withTask`, `process`, `manager` | **non** | oui |
| `--validate` sans exécuter | vérifie ses types et le bundle, ne l'exécute jamais | charge le crew |

Ce sont des opposés, pas deux orthographes de la même chose. Le moteur procédural itère les
agents et ne regarde jamais les tâches. L'adaptateur déclaratif n'invoque jamais un `.body()`.

**La règle :** si vous écrivez `.body()`, vous êtes en procédural. Si vous écrivez `withTask`,
vous êtes en déclaratif. Jamais les deux dans un fichier.

Une crew avec trois tâches soigneusement écrites qui se termine par `await crew.run()`
s'exécute, affiche un résultat et **ignore chaque tâche** ; elle journalise un avertissement
qui le dit, et la forme déclarative avertit symétriquement pour le `.body()` qu'elle
n'invoquera jamais. L'exécution reste fausse, mais pas en silence. C'est l'erreur la plus
coûteuse de ce DSL, d'où sa place en tête de page plutôt qu'en note de bas de page.

## Forme A — la crew déclarative

C'est la forme pour « plusieurs agents, plusieurs étapes, dont l'une dépend d'une autre ».
L'exemple travaillé est
[`examples/scripting/crew-review-desk/`](https://github.com/Orkeon/orkeon/blob/main/examples/scripting/crew-review-desk/README.md) :
trois agents relisent un diff et laissent un rapport markdown.

### Les agents

```ts
// pickTools n'est pas un global : c'est l'assistant propre à l'exemple (tools/index.ts).
import { pickTools } from "./tools/index.ts";

const scanner = agentBuilder()
    .name("scanner")
    .role("Change scanner")
    .goal("Establish what a change touches, factually and without judgement")
    .backstory(`Reads diffs for a living. Reports scope and refuses to speculate about
intent. Everything downstream depends on this being boring and correct.`)
    .tools(["file_read", "directory_read"])
    .withAutonomousTools(pickTools("diff_stats", "touched_files"))
    .maxIterations(6)
    .build();
```

Dans cette forme, `role`, `goal` et `backstory` **sont le prompt** (`role` est obligatoire).
Vagues, ils produisent des agents vagues. Le moteur procédural ne les envoie pas : là, les
propres appels `ctx.llm` de votre `body` sont tout le prompt.

### Les outils, trois surfaces

Un agent atteint les outils de trois façons, et elles ne sont pas interchangeables :

1. **Intégrés par nom** — `.tools(["file_read", "directory_read"])`. Résolus depuis le
   catalogue de l'hôte, et dans cette forme la résolution est *stricte* : un nom non
   enregistré fait échouer le run plutôt que de laisser discrètement l'agent avec un outil de
   moins. (Le moteur procédural vérifie les mêmes noms quand `ctx.llm.act` s'exécute : un nom
   inconnu fait rejeter l'appel par une `UnknownToolError`.)
2. **Outils TypeScript en instances** — `.withAutonomousTools([...])`, construits avec
   `toolBuilder()`. Ils voyagent avec le script : aucun enregistrement côté hôte ; ils appartiennent
   au run qui l'a chargé, et un outil qui prend le nom d'un outil de l'hôte est refusé. En forme
   procédurale, un `body` les appelle directement (`diffStats.execute({ diff })`), et
   `ctx.llm.act` les propose au modèle à côté des outils intégrés — quand le modèle en appelle
   un, son `execute` s'exécute dans le script.
3. **Impérativement, depuis un corps** — `tools.fileRead({ path })`, en camelCase, forme
   procédurale uniquement.

Écrire un outil demande un schéma et un handler. Notez l'argument de type : TypeScript ne lit
pas votre schéma JSON, déclarez donc la forme qu'il promet ou `input` sera `unknown`.

```ts
const diffStats = toolBuilder<{ diff: string }, { added: number; removed: number }>()
    .name("diff_stats")
    .description("Counts added and removed lines in a unified diff")
    .withSchema({
        type: "object",
        properties: { diff: { type: "string", description: "Unified diff text" } },
        required: ["diff"],
    })
    .execute((input) => {
        const lines = input.diff.split("\n");
        const added = lines.filter((l) => l.startsWith("+") && !l.startsWith("+++")).length;
        const removed = lines.filter((l) => l.startsWith("-") && !l.startsWith("---")).length;
        return { added, removed };
    })
    .build();
```

### Les tâches, et le DAG

Les tâches portent le travail. `withContext` est ce qui construit le graphe de dépendances :
une tâche qui en déclare une autre comme contexte s'exécute *après* elle et reçoit sa sortie.

```ts
const review = taskBuilder()
    .name("review")
    .agent(reviewer)
    .description("Using the scope report, review the same diff. Judge each flag.")
    .expectedOutput("A list of findings, each with a verdict and a one-line justification")
    .withContext(scan)          // <- s'exécute après `scan`, et reçoit sa sortie
    .build();
```

`expectedOutput` n'est pas décoratif non plus — c'est le contrat montré au modèle.

### Les livrables

Une tâche peut écrire sa sortie dans un fichier :

```ts
.deliverable({ path: "/output/review.md", source: "final_message", format: "markdown" })
```

`source` vaut `final_message` (le framework enregistre la réponse finale), `structured_output` (il
enregistre le JSON vérifié par le schéma), `tool_call` (l'agent écrit le fichier lui-même :
donnez-lui `file_write`, ou `docx_writer`, `xlsx_writer`, `image_generation`, `browser` pour ces
formats, sinon le chargement avertit et `orkeon run --validate` imprime une ligne `WARNING:`) ou
`none` (aucun fichier). Voir
[livrables vérifiés au chargement](../architecture/yaml-schema.md#livrables-vérifiés-au-chargement).

`/output` est un montage virtuel. Sans lui le run réussit quand même, et le fichier n'a
simplement nulle part où atterrir.

### Le handoff

```ts
const crew = crewBuilder()
    .name("review-desk")
    .process("sequential")
    .withAgents([scanner, reviewer, reporter])
    .withTasks([scan, review, report])
    .build();

globalThis.crew = crew;      // <- PAS `await crew.run()`
```

La définition peut alors être vérifiée sans rien exécuter — sans clé, sans modèle, en deux
secondes environ :

```bash
dotnet run --project src/scripting/Orkeon.Scripting.Cli -- \
    run examples/scripting/crew-review-desk/main.ork.ts --validate
```

```
VALIDATION OK: …/crew-review-desk/main.ork.ts (agents=3, tasks=3, tools resolved=5, decision=unspecified)
```

Ce contrôle n'existe que sur cette forme, et c'est une bonne raison de la préférer : il
attrape un nom d'outil non enregistré ou une tâche pointant vers un agent non déclaré avant
d'avoir dépensé un token. Sur un fichier procédural, `--validate` vérifie ce qu'il
peut sans l'exécuter — la directive de version, les types, le bundle esbuild — et imprime
`VALIDATION OK: … (procedural script: bundled, not run, decision=unknown)` ; il ne l'évalue jamais. Seule la source
du fichier d'entrée est lue pour le passage de relais : un script qui affecte `globalThis.crew`
dans un helper importé est procédural, pour `orkeon run` comme pour `--validate`.

## Forme B — le script procédural

Ici, le `.body()` de l'agent **est** le programme. À utiliser quand la logique est la vôtre et
le LLM une sous-routine, ou quand il n'y a pas de LLM du tout.

```ts
const calculator = agentBuilder()
    .name("Calculator").role("Computer").goal("Sum a list of numbers")
    .body((input, ctx) => {
        const total = [1, 2, 3, 4, 5].reduce((a, n) => a + n, 0);
        ctx.log.info(`computed total = ${total}`);
        return total;
    })
    .build();

await crewBuilder().withAgent(calculator).build().run();
```

### `ctx.llm.act` — une boucle d'agent en neuf lignes

`act` déroule le cycle LLM ⇄ appels d'outils sur les outils de l'agent — les intégrés qu'il a
choisis avec `.tools([...])` et ses instances `withAutonomousTool` — jusqu'à ce que le modèle
cesse de demander des outils ou que `maxIterations` (défaut 10) soit atteint. Elle se résout
en `{ output, iterations }` :

```ts
.body(async (input, ctx) => {
    const run = await ctx.llm.act("Summarise the release note in /script/notes.md", {
        system: "You are terse. Two sentences, no preamble.",
        maxIterations: 5,
        onDelta: (d) => ctx.log.info(d),
    });
    return run.output;
})
```

`system` sème un vrai message `role:"system"` qui persiste à chaque itération. Sans lui,
`act()` envoie un seul message utilisateur — identité et politique d'outils voyageant avec
l'autorité d'un utilisateur, et la gestion native du system des fournisseurs ne se déclenchant
jamais. Le `role` et le `goal` de l'agent ne sont pas ajoutés pour vous : dans cette forme,
c'est dans `system` qu'ils vont.

### L'état

Un agent peut porter un état, et il y a exactement une façon légale de le changer :

```ts
.withState(() => ({ count: 0 }))
.body(async (input, ctx) => {
    await ctx.state.with(prev => ({ ...prev, count: prev.count + 1 }));
    return ctx.state.count;
})
```

`with()` **remplace** l'état par ce que le callback retourne, sous un mutex — étalez donc les
champs que vous ne changez pas. Affecter directement (`ctx.state.count = 1`) lève une
exception : l'état est un proxy dont le trap `set` existe pour rendre cela bruyant plutôt que
perdu.

### Entrées, mémoire, erreurs

```ts
const topic = (globalThis.inputs?.topic as string) ?? "coffee";
```

```bash
… run examples/scripting/10-inputs-and-memory.ork.ts --inputs '{"topic":"orkeon"}'
```

`ctx.memory.crew` et `ctx.memory.agent` sont des stocks clé/valeur cloisonnés du script — pas la
mémoire de la crew qu'active `.memory(true)`, qui range le résultat de chaque tâche et rappelle les plus
proches avant chaque tâche, run après run ([Système de mémoire](../architecture/memory-system.md#la-mémoire-dune-crew--provider-et-portée)).
Ce que le run
rapporte, c'est `globalThis.result` — affectez-le explicitement : un fichier qui a un `await`
de premier niveau s'exécute enveloppé dans une fonction async, si bien que sa dernière
expression n'est jamais le résultat, et qu'un `const result` de premier niveau reste local à
l'enveloppe.

`onError` rend une action construite par une fabrique — **pas** une chaîne :

```ts
.onError((err) => ErrorAction.retry({ delay: 10, max: 3 }))
```

`ErrorAction.fail()`, `.skip()`, `.fallback(value)`, `.retry({...})`. Retourner quoi que ce
soit que le runtime ne reconnaît pas devient `fail()`. Le gestionnaire reçoit `{ code, message,
exception, attempt, agent }` ; aiguillez sur `err.code` (`rate_limit`, `network`, `timeout`,
`validation`…).

## Réglage de l'éditeur

Lancez `orkeon typings` dans votre projet : il écrit `orkeon.d.ts` dans `./.orkeon/`, et votre
script commence par `/// <reference path="./.orkeon/orkeon.d.ts" />`. Le fichier vient de
l'outil, il correspond donc au runtime — relancez la commande après une mise à jour. Pour figer
ou comparer les typings d'une release, chaque Release GitHub les joint sous le nom
`orkeon-typings-<version>.tar.gz`
([Réglage de l'éditeur](../reference/scripting-dsl.md#réglage-de-léditeur)). Dans un
clone, le build d'`Orkeon.Scripting` l'écrit aussi sous le `bin/<configuration>/net10.0/dist/`
de ce projet, depuis `src/scripting/Orkeon.Scripting/Typings/*.d.ts`. Copiez ensuite
[`tools/scripting-typecheck/tsconfig.base.json`](https://github.com/Orkeon/orkeon/blob/main/tools/scripting-typecheck/tsconfig.base.json).

Trois de ses options portent tout le poids, et les omettre produit des erreurs qui n'ont rien
à voir avec votre code :

- **`moduleDetection: "force"`** — sinon un `await crew.run()` au niveau supérieur est rejeté
  (TS1375) et un `const crew` au niveau supérieur entre en collision avec la globale `crew`
  (TS2451).
- **`target`/`lib` `ES2022`** — ce que le moteur supporte.
- **`types: []`** — il n'y a pas de Node ici. `process`, `require` et `Buffer` n'existent pas.

## Ce qu'est réellement le runtime

`.ork.ts` est transpilé par **esbuild** et exécuté par **Jint**. Cela a des conséquences qu'il
vaut mieux connaître avant d'en être surpris :

- **C'est la syntaxe TypeScript, pas le compilateur TypeScript.** Le runtime retire les types
  sans jamais les vérifier ; `orkeon run --validate` les vérifie, avec `tsc` s'il est installé (sauf si
  `Orkeon:Scripting:Toolchain:TypeCheck` vaut `Off`, et avant chaque run quand il vaut `Always`) — d'où
  l'importance du tsconfig ci-dessus.
- **Il n'y a ni Node ni DOM.** Pas de `fs`, pas de `fetch`, pas de `process`. L'accès aux
  fichiers passe par les outils ; `ctx.signal` est un jeton d'annulation .NET, pas un
  `AbortSignal`.
- **Un seul thread, pas de timers.** Les promesses et `await` fonctionnent — chaque
  continuation s'exécute sur l'unique thread qui pilote le script — mais il n'y a pas de
  `setTimeout`. Un appel hôte *synchrone* qui attend (les ponts `runCrew` / `request` de la
  CLI) bloque tout le script ; un appel attendu avec `await` (`ctx.llm.*`, `tools.*`,
  `ctx.delegate`, `ctx.receive`) ne suspend que sa propre chaîne, et les autres continuent.
- **`import` fonctionne entre vos propres fichiers**, résolu relativement au script : esbuild
  les assemble quand le fichier est exécuté depuis le disque, comme le fait `orkeon run`.

## Les erreurs et ce qu'elles veulent dire

| Message | Cause |
|---|---|
| `did not assign globalThis.crew` | Un runner qui ne charge que la forme déclarative (le démon `orkeon-host`, un hôte qui appelle `ScriptHost.LoadCrewFromFileAsync`) recevant un fichier finissant par `await crew.run()`. |
| La crew tourne mais chaque tâche est ignorée | L'inverse : `withTask` dans un fichier finissant par `await crew.run()`. |
| `Crew configuration references unknown tool(s): x` | Un nom dans `.tools([...])` absent du catalogue de l'hôte. Le message liste tous les noms disponibles. |
| `Agent 'a' lists unknown tool(s) in .tools([...])` (une `UnknownToolError`) | Le pendant procédural : `ctx.llm.act` refuse de tourner, avant tout appel au modèle, pour un agent dont `.tools([...])` nomme un outil que l'hôte n'offre pas. Le message liste ceux qui sont disponibles. |
| `FSM transition 'a.b' targets undeclared state 'c'` | Un `target` qui n'est pas une clé de `states`. |
| `stateGraph literal must declare an edge from START` | `edges` écrit comme un tableau. C'est un objet indexé par nœud source. |
| `stateGraph '…' has an invalid topology: … Graph has no path from START to END.` | Aucune route statique ; ajoutez-en une ou passez par une arête conditionnelle. |
| `StateMutationOutsideWithException` | `ctx.state.x = …` au lieu de `ctx.state.with(...)`. |
| `.concurrency must be positive` / `.concurrency(1) is the only value accepted` | `.concurrency(n)` avec n ≤ 0 ou n > 1 : la concurrence d'un agent est un mutex. |
| `RecursiveAgentInvocationError` (`RecursiveAgentInvocationException` en .NET) | `ctx.spawn` d'un agent portant le nom de l'appelant ; `spawn_agent`, `ctx.spawnBackground` ou `ctx.delegate` de l'agent appelant ou d'un agent qui l'a lancé ou lui a délégué (A → B → A) ; `crew.runAgent` / `crew.send` de l'agent de la dernière exécution vivante de la crew. |
| `.llm(...) takes an LlmConfig` | Un nom de modèle ou un littéral `{ provider, model }` passé à `.llm(...)`. Écrivez `.llm(llm.model("…"))` ; le fournisseur est celui de l'hôte. |
| `.withAutonomousTool(tool) takes what toolBuilder()…build() returns` | Un nom ou un objet simple. Les outils intégrés vont dans `.tools([...])`. |
| Un retry qui n'arrive jamais | `onError` rendant une chaîne au lieu de `ErrorAction.retry({...})`. |

## Hors périmètre, volontairement

Sur le chemin déclaratif, `globalThis.inputs` n'est jamais planté, et `budget()` ne borne la
crew que sous `.process("autonomous")` — tout autre process refuse la crew ; `.body()` n'y fait
rien non plus, et une crew qui porte un agent déclaré `readOnly()` (il ne fait que lire) est refusée au
chargement : seule la forme procédurale tient cette déclaration.
Il n'existe pas de méthode d'inclusion conditionnelle — gardez l'appel `withAgent`/`withTask`
avec un `if` à la place. `ctx.llm.embed` rend un vecteur bidon. La liste complète, avec ce que chacun
fait réellement, est dans
[Limites de conception](../reference/scripting-dsl.md#limites-de-conception).

## Où aller ensuite

- [Référence du DSL de scripting](../reference/scripting-dsl.md) — chaque méthode, et quelle forme l'honore.
- [DSL de scripting — architecture](../architecture/scripting.md) — ce qu'est le runtime et où il se situe.
- [Piloter des crews depuis le REPL](../architecture/coding-agent-ts.md) — lancer une crew depuis une commande `.cmd.ts`.
- [`examples/scripting/`](https://github.com/Orkeon/orkeon/blob/main/examples/scripting/README.md) — chaque extrait ci-dessus, exécutable.
