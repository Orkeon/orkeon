> 🇬🇧 [English version](../../guides/forge-library.md)

# L'atelier comme bibliothèque

`Orkeon.Forge` est l'atelier (`orkeon forge`, voir [Forger une équipe à partir d'un besoin](../getting-started/forge-a-team-from-a-need.md))
et la galerie de cas d'usage (`orkeon usecases`) sous forme de paquet NuGet. Un hôte .NET qui n'est pas le tool
`orkeon` (un service, un backend d'IDE, une coque de bureau) exécute le même atelier dans son processus, sur
**ses propres** fournisseurs LLM, secrets et journalisation, et reçoit des résultats typés au lieu d'un code
de sortie et de lignes imprimées.

> **Expérimental** (`ORKEXP011`, voir [les API expérimentales](../reference/experimental-apis.md)) : la surface
> peut changer dans une version mineure. `orkeon forge` et `orkeon usecases` sont cette bibliothèque derrière une
> ligne de commande ; ce qui a changé dans leur comportement depuis ce déplacement est listé dans le CHANGELOG.
> Le vocabulaire d'événements que publie l'atelier (`Orkeon.Constants.Protocol.ForgeEventKinds`) et ses codes
> (`Orkeon.Constants.Protocol.ForgeErrorCodes`) ne sont pas expérimentaux : voir
> [la politique de stabilité](../reference/stability.md).

```bash
dotnet add package Orkeon.Forge     # depends on Orkeon, Orkeon.Scripting and Orkeon.Tools
```

## Exécuter un cycle

```csharp
#pragma warning disable ORKEXP011
using Orkeon.Forge;

var workshop = new ForgeWorkshop(new ForgeWorkshopOptions
{
    Workspace = workspacePath,                 // absolute
    EngineHosts = new MyEngineHostFactory(),   // your IForgeEngineHostFactory
});

ForgeOutcome outcome = await workshop.ComposeAsync(
    new ForgeComposeRequest { Need = "Summarise the weekly sales report", Auto = true },
    new ForgeConversation
    {
        Events = new JsonLinesForgeEventSink(output),   // a TextWriter
        User = new MyUserChannel(),                     // your IForgeUserChannel: a design cycle needs one
    },
    cancellationToken);
```

`ForgeWorkshop` porte les verbes de l'atelier : `ComposeAsync` (le cycle : brief, composition, essai,
verdict), `PromoteAsync`, `RenameAsync`, `ReopenAsync`, `ScheduleAsync` et `RephraseAsync` (le besoin reformulé
par le modèle), qui prennent chacun un `CancellationToken` facultatif en dernier ; et deux lectures synchrones,
`ListSessions` et `ReadSession`. Chacun répond une valeur typée, jamais un code de sortie à interpréter :

- `ForgeOutcome` : `Succeeded`, `ExitCode` (les codes que renvoie `orkeon forge` : `ExitSuccess` 0, `ExitRefused` 1,
  `ExitFailed` 2, `ExitCancelled` 130), `Stop` (pourquoi le cycle s'est arrêté), `Message`, et la `Session` touchée
  (`ForgeSessionSummary`). Une nouvelle session que le verbe a refusée puis supprimée n'est nommée par aucun résultat.
- `ForgeSessionSnapshot` (de `ReadSession`) : la session telle qu'elle est sur disque, avec son
  `ForgeBudgetSnapshot` et sa transcription (`ForgeTranscriptTurn`), pour qu'un hôte dessine une session sans lire de
  fichiers. `ReadSession` répond null quand aucune session ne porte ce slug, et quand le slug n'en est pas un
  (ci-dessous).
- `ForgeRephraseOutcome` pour `RephraseAsync(need, events, cancellationToken)` : `ExitCode`, `Text`, `ErrorCode` et
  `Message` (ci-dessous).

### Refus, échecs et annulation

Les verbes ne lèvent pas d'exception pour ce qu'ils savent décrire ; ils se terminent par un résultat. Seul un
argument que la signature interdit (une requête ou une conversation null, un dossier d'équipe ou un nom vide) lève
`ArgumentException`.

- Un refus est `ExitRefused` (1), un échec que personne n'avait prévu `ExitFailed` (2). Un jeton annulé, ou un canal
  utilisateur qui se ferme au milieu d'une question, donne `ExitCancelled` (130) ; la session d'un cycle est
  sauvegardée et reprenable.
- Chaque code est une constante de `Orkeon.Constants.Protocol.ForgeErrorCodes`, sauf le refus d'un cas d'usage
  inconnu, qui porte le `USECASES-UNKNOWN-ID` propre à la galerie (`UseCaseErrorCodes.UnknownId`).
- Ce que produit un refus dépend de la conversation : **sur un flux** (une `ForgeConversation` sans `Terminal`, un
  hôte qui lit les événements) ou **sur un terminal** (`Terminal` renseigné, une personne qui lit les événements
  rendus). L'`error` porte son code et `terminal: true` ; `session.finished` ferme sur le statut que garde la
  session, ou `failed` quand il ne reste aucune session (jamais ouverte, ou supprimée avec le refus). L'outil
  `orkeon` écrit chaque avis sur stderr.

| Refus | Sur un flux | Sur un terminal |
|---|---|---|
| Un refus de `ComposeAsync`, `PromoteAsync` ou `ReopenAsync` trouvé avant que son travail ne commence : une requête qu'il ne peut pas traiter, un chemin hors des montages (l'espace de travail, le dossier lu, un accès refusé en route), une référence inconnue, une session inconnue ou corrompue, une session dans un état que le verbe refuse (la reprise d'une session en échec, un `Edit` hors de sa pause, la promotion d'une session qui n'est pas Ready), pas de chaîne de script, pas de modèle de langage, les réglages que l'hôte moteur refuse, une réouverture qui ne peut pas pointer sa session sur un dossier déplacé | `error`, `session.finished` | un avis, aucun événement |
| Les réglages refusés par un hôte qui a dit pourquoi lui-même (`Reported`) | `error`, `session.finished` | rien de la part de l'atelier |
| `FORGE-DECISION-UNAVAILABLE` (un crew `required`, le circuit de décision désactivé, hors `Dry`) | `session.started`, `error`, `session.finished`, et l'avis | `session.started`, `session.finished` rendus, et l'avis |
| Un `Edit` à court d'itérations (`FORGE-BUDGET-EXHAUSTED`) | `session.started`, `error`, `session.finished`, et l'avis | les mêmes événements rendus, et l'avis |
| Une adoption hors de sa pause (`FORGE-INVALID-STATE`) | `session.started`, `error`, `session.finished` | les mêmes événements rendus, et l'avis |
| Un blueprint édité refusé une fois lu | `session.started`, ses `error`, `session.finished` sur `paused` | les mêmes événements rendus |
| Une réouverture dont le dossier d'équipe est hors des montages, absent ou illisible (`FORGE-TEAM-UNREADABLE`) | `error`, `session.finished` | les mêmes événements rendus, et l'avis |
| Une promotion dont la destination est hors des montages ou dont l'écriture a échoué (`FORGE-PROMOTE-FAILED`) | `session.started`, `error`, `session.finished` sur `ready` | les mêmes événements rendus |
| Un refus de `ScheduleAsync` ou de `RenameAsync` | `error` | l'`error` rendue |
| Un accès que les montages refusent au milieu de `ScheduleAsync` ou de `RenameAsync` (`FORGE-PATH-OUTSIDE`) | `error`, et l'avis | un avis, aucun événement |

- Un échec (sortie 2) que l'atelier n'a pas prévu est dit par `Notices` quelle que soit la conversation et, sur un
  flux, est aussi une `error` `FORGE-ENGINE-CRASHED`, suivie de `session.finished` pour les verbes dont le flux se
  termine par lui. Une étape qui échoue dans un cycle relève du moteur : une `error` sous le code du moteur
  (`FORGE-STAGE-FAILED`…), puis `session.finished` sur `failed`, et aucun avis ; la phrase est le `Message` du
  résultat. Une annulation est un avis ; un cycle qui a déjà annoncé sa session ferme le flux sur le statut que
  garde la session.

| Verbe | Refus | Code |
|---|---|---|
| `ComposeAsync` | un `Format` ou un `CrewDecision` inconnu ; pas de `ForgeConversation.User` (sauf `Adopt`) ; un `ReadDirectory` qui n'est pas un dossier ; une reprise qui changerait le format ou le mode de décision de la session ; une adoption qui changerait son mode de décision ; `Adopt` sans `ResumeSlug` | `FORGE-REQUEST-INVALID` |
| `ComposeAsync` | un `Workspace` ou un `ReadDirectory` hors du système de fichiers de l'atelier, vérifié avant qu'aucune session ne soit ouverte ; un accès que ses montages refusent en chemin | `FORGE-PATH-OUTSIDE` |
| `ComposeAsync` | une `Reference` que le catalogue de l'atelier ne contient pas, avant qu'aucune session ne soit ouverte | `USECASES-UNKNOWN-ID` |
| `ComposeAsync`, `PromoteAsync` | un slug qui n'en est pas un, ou qui ne désigne aucune session | `FORGE-SESSION-UNKNOWN` |
| `ComposeAsync`, `PromoteAsync` | un fichier de session absent ou illisible | `FORGE-SESSION-CORRUPT` |
| `ComposeAsync`, `PromoteAsync` | une reprise d'une session en échec, une adoption hors de la pause `Dry`, un `Edit` d'une session qui n'est pas en pause avant son essai, une promotion d'une session qui n'est pas Ready | `FORGE-INVALID-STATE` |
| `ComposeAsync` | une session de script reprise et aucune chaîne d'outils de script | `FORGE-ESBUILD-MISSING` |
| `ComposeAsync` | l'hôte du moteur refuse ses réglages (`ForgeEngineHostRefusedException`, ou une `RunnerSettingsException` plus tard dans le cycle) | `FORGE-SETTINGS-REFUSED` |
| `ComposeAsync` | l'hôte du moteur n'a pas de modèle de langage | `FORGE-LLM-UNAVAILABLE` |
| `ComposeAsync` | un crew `required` et le circuit de décision de l'hôte désactivé ; une exécution `Dry` ne fait qu'avertir, puisqu'elle s'arrête avant l'essai | `FORGE-DECISION-UNAVAILABLE` |
| `PromoteAsync` | un `Workspace` hors du système de fichiers de l'atelier | `FORGE-PATH-OUTSIDE` |
| `PromoteAsync` | une `Destination` hors du système de fichiers de l'atelier, ou une écriture qui a échoué : la session reste Ready | `FORGE-PROMOTE-FAILED` |
| `ReopenAsync` | un `Workspace` hors du système de fichiers de l'atelier | `FORGE-PATH-OUTSIDE` |
| `ReopenAsync` | un dossier d'équipe hors du système de fichiers de l'atelier, absent, ou ne contenant aucun crew qu'il sache relire | `FORGE-TEAM-UNREADABLE` |
| `ScheduleAsync` | un dossier d'équipe hors du système de fichiers de l'atelier, absent, ou ne contenant aucun lanceur | `FORGE-TEAM-UNREADABLE` |
| `ScheduleAsync` | les refus propres au planificateur | `FORGE-SCHEDULE-NONE`, `FORGE-SCHEDULE-NAME-TAKEN`, `FORGE-SCHEDULE-REFUSED` |
| `RenameAsync` | un `Workspace` hors du système de fichiers de l'atelier | `FORGE-PATH-OUTSIDE` |
| `RenameAsync` | un dossier d'équipe hors du système de fichiers de l'atelier, absent, ou ne contenant aucune équipe | `FORGE-TEAM-UNREADABLE` |
| `RenameAsync` | les refus propres au renommage, et le code propre au planificateur quand la remise en place d'une planification a échoué | `FORGE-RENAME-TAKEN`, `FORGE-RENAME-FAILED`, `FORGE-SCHEDULE-STILL-INSTALLED`, `FORGE-SCHEDULE-REFUSED`… |

Tous sont des sorties 1. Un cycle qui tourne y ajoute les codes propres au moteur, chacun avec son code de sortie
(`FORGE-BRIEF-INCOMPLETE`, `FORGE-BLUEPRINT-INVALID` ; `FORGE-BUDGET-EXHAUSTED`, qui est une sortie 0 avec
`session.finished` sur `abandoned`…) : [la liste de la commande](../reference/cli.md#orkeon-forge) est
la liste complète.

**Slugs.** Un slug de session est un nom de dossier sous `SessionsDirectory`. Un slug vide, valant `.` ou `..`, se
terminant par un point ou une espace, contenant `/`, `\`, `:` ou un caractère qu'un nom de fichier ne peut pas
contenir, ou absolu ne désigne aucune session : il n'est jamais transformé en chemin. Le dossier qu'il nomme doit en
outre être un enfant direct du dossier des sessions.

**Une nouvelle session refusée.** Une nouvelle session refusée une fois ouverte (les réglages que l'hôte refuse,
aucun modèle de langage, un crew `required` sans circuit de décision, un accès que les montages refusent avant
`session.started`) est supprimée, et le flux se ferme sur `failed` ; une session reprise garde son statut et reprend
une fois la cause corrigée.

**Reformulation.** `RephraseAsync` ne lève jamais d'exception. Sortie 0 : `Text` contient la réponse, `ErrorCode` et
`Message` sont null. Sortie 1 : `FORGE-REQUEST-INVALID` (un besoin vide), `FORGE-SETTINGS-REFUSED`,
`FORGE-LLM-UNAVAILABLE` ou `FORGE-REPHRASE-EMPTY`. Sortie 2 : `FORGE-REPHRASE-FAILED` (l'appel au modèle ou l'hôte du
moteur a échoué). Sur 1 et 2, `Text` est null et `ErrorCode` et `Message` sont renseignés. Sortie 130 : `Text` et
`ErrorCode` null, `Message` renseigné. Avec un sink `events`, un refus ou un échec est un événement `error` et la
réponse un événement `need.rephrased` ; une reformulation n'a pas de session, donc pas de `session.finished`.

**Numérotation des événements.** Chaque appel de verbe écrit ses événements par un seul rédacteur : `seq` commence à
1 à chaque appel et court jusqu'à sa fin, quelle que soit la façon dont il se termine. Un hôte qui garde un même sink
d'un appel à l'autre voit `seq` repartir à chaque appel.

`ListSessions` et `ReadSession` ne sont pas des verbes : un espace de travail hors du système de fichiers de l'atelier
leur fait lever `FileAccessDeniedException`.

## La jointure des services de l'hôte

L'atelier a besoin d'un moteur : fournisseurs LLM, secrets, RAG, journalisation. Il n'en construit pas, c'est
l'hôte qui le fait, par `IForgeEngineHostFactory` :

- `Create(ForgeEngineHostRequest)` renvoie un `IForgeEngineHost` : ses `Services` (un `IServiceProvider`),
  `HasLanguageModel`, et les `MountWarnings` que l'hôte a relevés. La requête nomme le `Purpose` (`Cycle` ou
  `Rephrase`), le `MountPlan` calculé par l'atelier (`/workspace`, `/forge`, `/output` et les dossiers confirmés ;
  vide pour une reformulation) et un rappel `AddForgeServices` que l'hôte applique une fois à sa collection de
  services, pendant qu'il construit son conteneur.
- `IForgeEngineHost.Dispose` doit être idempotent : l'atelier peut libérer un hôte avant de supprimer une session
  refusée sur lui, puis encore en quittant l'opération.
- `IsScriptToolchainAvailable()` et `LauncherSettingsPath`, membres de la fabrique (`IForgeEngineHostFactory`) et non
  d'un hôte, disent si les scripts peuvent être empaquetés et où vivent les réglages du lanceur.
- Un hôte qui ne peut pas servir une requête lève `ForgeEngineHostRefusedException` ; l'atelier la transforme en
  `ForgeOutcome` refusé (code de sortie 1, `FORGE-SETTINGS-REFUSED`). Dans un cycle, les `MountWarnings` qu'elle porte
  partent d'abord en avertissements `FORGE-MOUNT-AMBIGUOUS`, sur le même rédacteur que le refus. Avec `Reported` à
  vrai, l'hôte a déjà prévenu la personne : un terminal n'obtient aucun avis, un flux obtient l'`error` et le
  `session.finished` de clôture ; ses `MountWarnings` sont émis malgré tout, avant eux.

### Ce que `Services` doit contenir

Pour un cycle, l'atelier résout :

- **obligatoires** : `ILoggerFactory`, `IConfiguration`, `IFileSystemService` (le système de fichiers des agents
  sur le `MountPlan` de la requête), `ICrewFactory`, `ICrewOrchestrationService`, `ICrewDefinitionLoader` (l'essai
  d'un crew YAML), `IPathValidator` (un cycle qui lance son essai, `Dry` à faux), `IDecisionModel` (quand le circuit
  de décision est actif), et ce qu'enregistre `AddForgeServices` ;
- **utilisés s'ils sont présents** : `ILlmProvider`, `ILlmProfileRegistry`, `IPermissionGate`, `ILlmDeltaSink`,
  `IToolInvocationPipeline`, `IConversationPruner`, `ISystemOnePicker`, `DecisionCircuitOverride`, et
  `IFileSystemScope` avec `FileSystemRegistry` (sans les deux, l'ensemble de montages de l'essai n'est pas
  activé).

Une reformulation ne résout que `ILlmProvider`. La façon prise en charge de tout obtenir est
`Orkeon.Hosting.RunnerHost.Build(...)` sur le `MountPlan` de la requête, en appelant `AddForgeServices` dans son
`configureServices`, comme le fait la fabrique du tool `orkeon` (`CliForgeEngineHostFactory`). Cette fabrique
ajoute aussi ce qu'un hôte devrait reproduire : les modules de fournisseurs LLM du tool, les services RAG
qu'enregistre `orkeon run` (le reranker ONNX), l'emplacement par défaut de l'empreinte d'embeddings sur le montage
de la session (`/forge/embedding-fingerprint.json`), et, avant de construire l'hôte, les gardes qui refusent une
entrée de réglages sur une racine réservée (`/sandbox`) et une sélection de montages que les réglages ne peuvent pas
résoudre. La fabrique reste dans le tool.

## Conversation, événements et canal utilisateur

Une `ForgeConversation` est tout ce par quoi l'atelier répond, le tout optionnel sauf les événements :

- `Events` (`IForgeEventSink`) : l'atelier publie des enregistrements `Orkeon.Application.Runs.RunEvent` dont les
  genres sont les constantes de `Orkeon.Constants.Protocol.ForgeEventKinds`. `JsonLinesForgeEventSink` les écrit un
  document JSON par ligne : c'est le sink avec lequel `orkeon forge --events jsonl` écrit son flux, de sorte qu'un
  programme (Studio, un front web) qui lit ce flux lit la sortie du sink, avec le même protocole (voir
  [le bus d'événements de run](../architecture/run-event-bus.md)). `ForgeEventKinds.Inbound` liste les genres qu'un
  client écrit en retour : `user.message`, `decision.made`, `blueprint.edited`, `folders.confirmed` et
  `folders.filled`. `folders.filled` va dans les deux sens : le client l'écrit une fois les dossiers retenus remplis,
  puis l'atelier l'émet avec ce qu'il a trouvé (`{ "folders": [{ "path", "entries" }] }`).
- `User` (`IForgeUserChannel`) : tout le côté de la personne dans un cycle de conception : les messages de
  l'entretien, les décisions entre options, un blueprint amendé, les dossiers confirmés et l'étape de remplissage
  (`ReadUserMessageAsync`, `ReadDecisionAsync`, `ReadBlueprintAsync`, `ReadFoldersAsync`, `ReadFolderFillAsync`). Un
  cycle de conception en exige un : sans lui, `ComposeAsync` est refusé (`FORGE-REQUEST-INVALID`, code de sortie 1)
  avant que rien ne soit écrit. Adopter l'équipe d'une session reprise (`Adopt`) ne demande rien.
- `Notices` (`IForgeNotices`) : les phrases dites hors du flux (un refus sur un terminal, un échec, un repli).
  `Terminal` (un `TextWriter`) : renseigné quand une personne lit le flux rendu ; il change la façon dont les refus
  sont dits (ci-dessus).

Le tool garde le rendu terminal et les canaux stdin/stdout.

## Planification

Promouvoir une équipe peut la planifier sur la machine. `ForgeOperatingSystem`
(`ForgeWorkshopOptions.OperatingSystem` ; `ForgeOperatingSystem.Current()` pour la machine du processus)
porte la plateforme, le dossier des unités systemd, une horloge et un `IForgeOsCommands`, seule jointure par
laquelle l'atelier lance le planificateur : `schtasks` sous Windows, `systemctl --user` (un timer utilisateur
systemd) sous Linux, la `crontab` de l'utilisateur partout ailleurs, macOS compris.
`ScheduleAsync(teamDirectory, ForgeScheduleAction.Install | Check | Remove, conversation)` passe par elle. Un hôte
serveur fournit ses propres `IForgeOsCommands`, ou un qui refuse : l'atelier n'atteint jamais le
planificateur de l'hôte dans son dos.

## La galerie de cas d'usage

`Orkeon.Forge.UseCases` porte `UseCaseCatalog` (les exemples de `examples/usecases.json`, embarqués avec leurs
fichiers de crew et leurs données, sous la forme `UseCaseCatalog.Embedded` ; `UseCaseCatalog.Load` en lit un autre),
`UseCase`, `UseCaseLanguages`, `UseCaseExporter` (copier un cas d'usage dans un dossier) et `UseCaseSearchEngine`.

- **Le catalogue** est immuable : `UseCases` et `Languages`, ainsi que les collections de chaque `UseCase`, gardent
  l'ordre du manifeste et ne peuvent pas être modifiés. Un manifeste qui nomme un id deux fois ou contient un id vide
  est refusé. `Get(id)` lève `ArgumentException` sur un id vide et `KeyNotFoundException` sur un id inconnu ;
  `TryGet` répond faux.
- **Le catalogue de l'atelier.** `ForgeWorkshopOptions.UseCases` est le catalogue dont la `Reference` d'une
  composition est un id, et celui où une session reprise retrouve sa référence enregistrée ; null désigne le
  catalogue intégré. Un hôte qui a son propre catalogue donne le même à chaque atelier sur un espace de travail. Le
  tool `orkeon` utilise toujours le catalogue intégré.
- **La recherche** classe par le sens avec un modèle d'embeddings local ; le modèle est une jointure, un
  `Func<IEmbeddingProvider> loadModel` que l'hôte passe à `UseCaseSearchEngine(catalog, policy, loadModel)`
  (`UseCaseLocalModel` est le choix du tool, le modèle BGE-micro sur la machine d'`Orkeon.Tools.Embeddings.Local`).
  `loadModel` est obligatoire, même pour une politique qui ne cherche jamais par le sens : un hôte qui ne veut aucun
  modèle passe un chargeur qui lève une exception, et la recherche se fait par termes, en le disant dans
  `UseCaseAnswer.Degraded`. Le moteur possède ce que renvoie le chargeur : il libère un fournisseur `IDisposable`
  dans `Dispose`, ou dès qu'il échoue à calculer les embeddings des fiches. Un hôte qui fournit une instance partagée
  (un singleton de son conteneur) l'enveloppe dans un fournisseur dont la libération ne fait rien. Une recherche
  annulée lève `OperationCanceledException` ; `Dispose` pendant une recherche libère le modèle une fois cette
  recherche terminée, et seule une recherche lancée après `Dispose` lève `ObjectDisposedException`.

`UseCaseExporter.Export(catalog, useCase, destination, language)`, et la surcharge qui prend un
`IFileSystemService` en dernier, appliquent les règles d'export de la galerie avant d'écrire le moindre octet. Elles
ne lisent que l'id du cas d'usage, et copient la fiche du catalogue portant cet id :

- `UseCaseExportRefusedException`, dont le `Code` est `USECASES-UNKNOWN-ID` pour un id que le catalogue ne contient
  pas, `USECASES-NOT-IMPORTABLE` pour un cas d'usage de référence seulement (cherchable et lisible, jamais exporté)
  et `USECASES-DESTINATION-NOT-EMPTY` pour une destination qui est un fichier ou un dossier non vide (un export ne
  fusionne jamais) ;
- `ArgumentException` pour une destination relative ;
- avec la surcharge qui prend un `IFileSystemService`, `FileAccessDeniedException` pour une destination hors des
  montages du système de fichiers, sans rien écrire. La surcharge sans système de fichiers écrit sur le disque de la
  machine, où que soit la destination : elle n'a pas de montages pour refuser.

`UseCaseExporter.EnsureExportable(useCase)` fait la seule vérification de référence seulement, pour un appelant qui
n'a pas encore de destination. Un export qui échoue en cours de route, quelle qu'en soit l'erreur, reprend ce qu'il
avait écrit (la destination qu'il avait créée, ou ce qu'il avait écrit dans une destination vide) et lève sa propre
erreur. Avec un système de fichiers d'hôte, cette promesse tient dans la mesure où le système de fichiers le permet :
il doit accorder Read sur la destination (et lister chaque entrée), Write et Create pour exporter, et Delete pour
reprendre un export échoué.

## Ce qui reste dans le tool

L'analyse des arguments, le rendu terminal, les canaux utilisateur stdin/stdout et
`CliForgeEngineHostFactory` (l'hôte du moteur construit depuis le fichier de réglages) sont dans
`Orkeon.Scripting.Cli`, le tool `orkeon`. La bibliothèque n'a ni console ni lecture de fichier de réglages.

## Accès fichier

Tout fichier que la bibliothèque lit ou écrit (le dossier des sessions, les dossiers de l'essai, l'extraction du
pack d'assistant, les dossiers d'équipe que touchent une promotion, un renommage ou une planification, l'export de la
galerie) passe par un `IFileSystemService`. `ForgeWorkshopOptions.FileSystem` est la façon dont un hôte projette ses
propres racines : les chemins que reçoit l'atelier (`Workspace`, dossiers d'équipe, destination d'une promotion,
dossier lu) sont des chemins de l'hôte, résolus à travers lui, et un chemin hors de tous les montages qu'il donne est
refusé (voir [Refus](#refus-échecs-et-annulation)). Les chemins que l'atelier rapporte (le flux d'événements, les
documents de session, les plans de montage) restent les chemins physiques de l'hôte.

Ce système de fichiers est celui de l'hôte, pas celui que reçoivent ses agents :

- **Pas le service des agents.** L'`IFileSystemService` qu'un hôte enregistre pour ses agents (`internalAccess` à
  faux, portées d'agent, le `PathValidator` côté agents) n'est pas celui à donner à l'atelier : ce validateur refuse
  l'écriture d'un script, et une promotion écrit les lanceurs de l'équipe (`run.sh`, `run.cmd`).
- **Ce qu'il faut construire.** Des montages sur les propres racines de l'hôte, avec les droits
  `Read | Write | Create | Delete`, et un validateur de chemins qui autorise les extensions de script.
- **Adossé au disque.** Le service n'a ni renommage de dossier, ni déplacement qui refuse une destination existante,
  ni mode de fichier : l'atelier fait ces trois opérations (un renommage, une promotion, le bit exécutable des
  lanceurs) sur les chemins physiques que le service a résolus et dont il a vérifié les droits requis. Un système de
  fichiers en mémoire ou distant, ou une vue qui projette ailleurs, ne les verrait pas.
- **Aucun contexte capturé.** L'atelier attend les tâches du service de façon synchrone. Un service qui reprend sur un
  contexte de synchronisation capturé se bloque quand une opération de l'atelier est attendue depuis le thread de ce
  contexte (un thread d'interface WPF ou WinForms) : le service d'un hôte attend avec `ConfigureAwait(false)`, ou
  l'hôte lance l'opération hors de ce thread (`Task.Run`).
- **Liens entre montages.** Un système de fichiers fourni par l'hôte garde la règle de son registre : un lien ou une
  jonction d'un de ses montages vers un autre est refusé, sauf si le registre positionne
  `FileSystemRegistry.MountsShareOneTrustDomain` (voir
  [la conformité VFS](../architecture/vfs-compliance.md#mounts-droits-et-visibilité)).
- **Laissé à null**, l'atelier utilise son propre système de fichiers sur la machine : sous Unix `/` avec tous les
  droits ; sous Windows aucun lecteur n'est sondé d'avance, et chaque racine (un lecteur, un partage UNC) est montée
  avec tous les droits la première fois qu'un chemin sous elle sert, comme une racine montée plus tard sous Unix. Ses
  montages forment un seul domaine de confiance : un lien ou une jonction d'une racine vers une autre est suivi, et
  les droits des deux montages s'appliquent. Un chemin mal formé (vide, contenant un NUL, trop long) ou une boucle de
  liens en chemin est traité comme absent ; un lien pendant compte comme présent, comme le répond `File.Exists` sous
  Unix.

Un déplacement de dossier (un renommage, une promotion) est un seul renommage atomique sur le disque, fait après que
le service a vérifié les droits (`Delete` sur la source, `Create` sur la destination) : un échec laisse le dossier
entier là où il était, et les deux dossiers doivent être sur le même volume. Un déplacement de fichier sans écrasement
refuse une destination créée entre-temps. Ce que le planificateur installe dans les dossiers propres au système
d'exploitation (les unités utilisateur systemd) est hors du système de fichiers : cela appartient au système
d'exploitation.
