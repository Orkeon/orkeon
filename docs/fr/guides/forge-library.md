# L'atelier comme bibliothèque

`Orkeon.Forge` est l'atelier (`orkeon forge`, voir [Forger une équipe à partir d'un besoin](../getting-started/forge-a-team-from-a-need.md))
et la galerie de cas d'usage (`orkeon usecases`) sous forme de paquet NuGet. Un hôte .NET qui n'est pas le tool
`orkeon` (un service, un backend d'IDE, une coque de bureau) exécute le même atelier dans son processus, sur
**ses propres** fournisseurs LLM, secrets et journalisation, et reçoit des résultats typés au lieu d'un code
de sortie et de lignes imprimées.

> **Expérimental** (`ORKEXP011`, voir [les API expérimentales](../reference/experimental-apis.md)) : la surface
> peut changer dans une version mineure. Le comportement de `orkeon forge` et de `orkeon usecases` ne change
> pas avec ce déplacement. Le vocabulaire d'événements que publie l'atelier
> (`Orkeon.Constants.Protocol.ForgeEventKinds`) n'est pas expérimental : voir
> [la politique de stabilité](../reference/stability.md).

```bash
dotnet add package Orkeon.Forge     # dépend d'Orkeon, d'Orkeon.Scripting et d'Orkeon.Tools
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

- `ForgeOutcome` : `Succeeded`, `ExitCode` (les codes que renvoie `orkeon forge` : `ExitSuccess` 0,
  `ExitRefused` 1, `ExitFailed` 2, `ExitCancelled` 130), `Stop` (pourquoi le cycle s'est arrêté), `Message`, et
  la `Session` touchée (`ForgeSessionSummary`).
- `ForgeSessionSnapshot` (de `ReadSession`, null quand aucune session ne porte ce slug) : la session telle
  qu'elle est sur disque, avec son `ForgeBudgetSnapshot` et sa transcription (`ForgeTranscriptTurn`), pour qu'un
  hôte dessine une session sans lire de fichiers.
- `ForgeRephraseOutcome` pour `RephraseAsync` (`Text`, ou `ErrorCode` et `Message`).

### Refus, échecs et annulation

Les verbes ne lèvent pas d'exception pour ce qu'ils savent décrire ; ils se terminent par un résultat :

- Un refus est `ExitRefused` (1) : une requête invalide, un réglage que refuse l'hôte du moteur
  (`ForgeEngineHostRefusedException`, `FORGE-SETTINGS-REFUSED` ; les `MountWarnings` qu'elle porte partent en
  avertissements `FORGE-MOUNT-AMBIGUOUS` avant le refus), un chemin que le système de fichiers de l'hôte ne projette
  pas. Un chemin hors des montages est refusé avant toute écriture : `ComposeAsync` émet `FORGE-PATH-OUTSIDE` et
  ferme le flux par `session.finished` (`failed`) avant d'ouvrir la moindre session ; `PromoteAsync` émet
  `FORGE-PROMOTE-FAILED` puis `session.finished`, la session restant Ready ; `ReopenAsync` et `ScheduleAsync`
  émettent `FORGE-TEAM-UNREADABLE`. Un espace de travail hors des montages, ou un accès que les montages refusent en
  chemin, donne `FORGE-PATH-OUTSIDE` pour tous les verbes, suivi de `session.finished` (`failed`) pour les verbes
  dont le flux se termine par lui. Un slug de session absolu, qui contient un séparateur, ou qui vaut `.` ou `..`
  ne désigne aucune session.
- Tout imprévu est `ExitFailed` (2), avec sa phrase dans `Message` et en avis.
- Un jeton annulé, ou un canal utilisateur qui se ferme au milieu d'une question, donne `ExitCancelled` (130) ; la
  session d'un cycle est sauvegardée et reprenable.

`ListSessions` et `ReadSession` ne sont pas des verbes : un espace de travail hors du système de fichiers de l'hôte
leur fait lever `FileAccessDeniedException`.

## La jointure des services de l'hôte

L'atelier a besoin d'un moteur : fournisseurs LLM, secrets, RAG, journalisation. Il n'en construit pas, c'est
l'hôte qui le fait, par `IForgeEngineHostFactory` :

- `Create(ForgeEngineHostRequest)` renvoie un `IForgeEngineHost` : ses `Services` (un `IServiceProvider`),
  `HasLanguageModel`, et les `MountWarnings` que l'hôte a relevés. La requête nomme le `Purpose` (`Cycle` ou
  `Rephrase`), le `MountPlan` calculé par l'atelier (`/workspace`, `/forge`, `/output` et les dossiers confirmés ;
  vide pour une reformulation) et un rappel `AddForgeServices` que l'hôte applique une fois à sa collection de
  services, pendant qu'il construit son conteneur.
- `IsScriptToolchainAvailable()` et `LauncherSettingsPath` disent si les scripts peuvent être empaquetés et
  où vivent les réglages du lanceur.
- Un hôte qui ne peut pas servir une requête lève `ForgeEngineHostRefusedException` ; l'atelier la
  transforme en `ForgeOutcome` refusé (code de sortie 1). Avec `Reported` à vrai, l'hôte a déjà prévenu
  l'utilisateur : l'atelier n'émet aucune `error`, seulement le `session.finished` de clôture.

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
  genres sont les constantes de `Orkeon.Constants.Protocol.ForgeEventKinds`. `JsonLinesForgeEventSink` les écrit
  comme le flux `orkeon forge --events jsonl`, **octet pour octet** : un programme (Studio, un front web) qui lit
  ce flux aujourd'hui lit demain la sortie du sink, avec le même protocole (voir
  [le bus d'événements de run](../architecture/run-event-bus.md)).
- `User` (`IForgeUserChannel`) : les questions que pose l'atelier (le message, le blueprint, les dossiers
  proposés, la décision entre options). Un cycle de conception en exige un : sans lui, `ComposeAsync` est refusé
  (code de sortie 1) avant que rien ne soit écrit. Adopter l'équipe d'une session reprise (`Adopt`) ne demande rien.
- `Notices` (`IForgeNotices`) et `Terminal` (un `TextWriter`) : avertissements et lignes lisibles.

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
fichiers de crew et leurs données), `UseCase`, `UseCaseLanguages`, `UseCaseExporter` (copier un cas d'usage
dans un dossier) et `UseCaseSearchEngine`. La recherche classe par le sens avec un modèle d'embeddings local ;
le modèle est une jointure, un `Func<IEmbeddingProvider>` que l'hôte passe au moteur (`UseCaseLocalModel` est le
choix du tool, le modèle BGE-micro sur la machine d'`Orkeon.Tools.Embeddings.Local`). Un hôte sans ce modèle
passe son propre fournisseur, ou aucun et garde la voie par mots-clés.

`UseCaseExporter.Export` applique lui-même les règles d'export de la galerie, avant d'écrire le moindre octet : il
lève `UseCaseExportRefusedException`, dont le `Code` est `USECASES-NOT-IMPORTABLE` pour un cas d'usage de
référence seulement (cherchable et lisible, jamais exporté) et `USECASES-DESTINATION-NOT-EMPTY` pour une destination
qui est un fichier ou un dossier non vide (un export ne fusionne jamais). `UseCaseExporter.EnsureExportable(useCase)`
fait la première vérification seule, pour un appelant qui n'a pas encore de destination. Une écriture que le disque
refuse en cours de route reprend ce que l'export avait écrit.

## Ce qui reste dans le tool

L'analyse des arguments, le rendu terminal, les canaux utilisateur stdin/stdout et
`CliForgeEngineHostFactory` (l'hôte du moteur construit depuis le fichier de réglages) sont dans
`Orkeon.Scripting.Cli`, le tool `orkeon`. La bibliothèque n'a ni console ni lecture de fichier de réglages.

## Accès fichier

Tout fichier que la bibliothèque lit ou écrit (le dossier des sessions, les dossiers de l'essai, l'extraction du
pack d'assistant, les dossiers d'équipe que touchent une promotion, un renommage ou une planification, l'export de la
galerie) passe par un `IFileSystemService`. `ForgeWorkshopOptions.FileSystem` est la façon dont un hôte projette ses
propres racines : les chemins que reçoit l'atelier (`Workspace`, dossiers d'équipe, destination d'une promotion,
dossier lu) sont des chemins de l'hôte, résolus à travers lui, et un chemin hors de tous ses montages est refusé
(voir [Refus](#refus-échecs-et-annulation)). Les chemins que l'atelier rapporte (le flux d'événements, les documents
de session, les plans de montage) restent les chemins physiques de l'hôte.

Ce système de fichiers est celui de l'hôte, pas celui que reçoivent ses agents :

- **Pas le service des agents.** L'`IFileSystemService` qu'un hôte enregistre pour ses agents (`internalAccess` à
  faux, portées d'agent, le `PathValidator` côté agents) n'est pas celui à donner à l'atelier : ce validateur refuse
  l'écriture d'un script, et une promotion écrit les lanceurs de l'équipe (`run.sh`, `run.cmd`).
- **Ce qu'il faut construire.** Des montages sur les propres racines de l'hôte, avec les droits
  `Read | Write | Create | Delete`, et un validateur de chemins qui autorise les extensions de script.
- **Laissé à null**, l'atelier utilise les racines de la machine (`/` sous Unix, chaque lecteur prêt sous Windows)
  avec tous les droits, et monte une racine qu'il n'a pas encore vue (un partage UNC, un lecteur connecté plus
  tard) la première fois qu'un chemin sous elle sert.

Un déplacement de dossier (un renommage, une promotion) est un seul renommage atomique sur le disque, fait après que
le service a vérifié les droits (`Delete` sur la source, `Create` sur la destination) : un échec laisse le dossier
entier là où il était, et les deux dossiers doivent être sur le même volume. `UseCaseExporter.Export` a une
surcharge qui prend le même système de fichiers en dernier argument. Ce que le planificateur installe dans les
dossiers propres au système d'exploitation (les unités utilisateur systemd) est hors du système de fichiers : cela
appartient au système d'exploitation.
