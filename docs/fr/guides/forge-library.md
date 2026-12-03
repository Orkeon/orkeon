# L'atelier comme bibliothèque

`Orkeon.Forge` est l'atelier (`orkeon forge`, voir [Forger une équipe à partir d'un besoin](../getting-started/forge-a-team-from-a-need.md))
et la galerie de cas d'usage (`orkeon usecases`) sous forme de paquet NuGet. Un hôte .NET qui n'est pas le tool
`orkeon` (un service, un backend d'IDE, une coque de bureau) exécute le même atelier dans son processus, sur
**ses propres** fournisseurs LLM, secrets et journalisation, et reçoit des résultats typés au lieu d'un code
de sortie et de lignes imprimées.

> **Expérimental** (`ORKEXP011`, voir [les API expérimentales](../reference/experimental-apis.md)) : la surface
> peut changer dans une version mineure. Le comportement de `orkeon forge` et de `orkeon usecases` ne change
> pas avec ce déplacement.

```bash
dotnet add package Orkeon.Forge     # dépend d'Orkeon, d'Orkeon.Scripting et d'Orkeon.Tools
```

## Exécuter un cycle

```csharp
#pragma warning disable ORKEXP011
var workshop = new ForgeWorkshop(new ForgeWorkshopOptions
{
    Workspace = workspacePath,
    EngineHosts = new MyEngineHostFactory(),
});

ForgeOutcome outcome = await workshop.ComposeAsync(
    new ForgeComposeRequest { Need = "Résumer le rapport hebdomadaire des ventes", Auto = true },
    new ForgeConversation { Events = new JsonLinesForgeEventSink(output) });
```

`ForgeWorkshop` porte les verbes de l'atelier : `ComposeAsync` (le cycle : brief, composition, essai,
verdict), `PromoteAsync`, `RenameAsync`, `ReopenAsync`, `ScheduleAsync`, `RephraseAsync` (le besoin reformulé
par le modèle), `ListSessions` et `ReadSession`. Chacun répond une valeur typée, jamais un code de sortie à
interpréter :

- `ForgeOutcome` : `Succeeded`, `ExitCode` (les codes que renvoie `orkeon forge`), `Stop` (pourquoi le cycle
  s'est arrêté), `Message`, et la `Session` touchée (`ForgeSessionSummary`).
- `ForgeSessionSnapshot` (de `ReadSession`) : la session telle qu'elle est sur disque, avec son
  `ForgeBudgetSnapshot` et sa transcription (`ForgeTranscriptTurn`), pour qu'un hôte dessine une session sans
  lire de fichiers.
- `ForgeRephraseOutcome` pour `RephraseAsync`.

## La jointure des services de l'hôte

L'atelier a besoin d'un moteur : fournisseurs LLM, secrets, RAG, journalisation. Il n'en construit pas, c'est
l'hôte qui le fait, par `IForgeEngineHostFactory` :

- `Create(ForgeEngineHostRequest)` renvoie un `IForgeEngineHost` : ses `Services` (un `IServiceProvider`),
  `HasLanguageModel`, et les `MountWarnings` que l'hôte a relevés. La requête nomme le `Purpose` (un cycle ou
  une reformulation), le `MountPlan` calculé par l'atelier et un rappel `AddForgeServices` que l'hôte applique
  à sa collection de services.
- `IsScriptToolchainAvailable()` et `LauncherSettingsPath` disent si les scripts peuvent être empaquetés et
  où vivent les réglages du lanceur.
- Un hôte qui ne peut pas servir une requête lève `ForgeEngineHostRefusedException` ; l'atelier la
  transforme en `ForgeOutcome` refusé (code de sortie 1).

La fabrique du tool `orkeon` (`CliForgeEngineHostFactory`) construit l'hôte depuis le fichier de réglages
comme avant ; elle reste dans le tool.

## Conversation, événements et canal utilisateur

Une `ForgeConversation` est tout ce par quoi l'atelier répond, le tout optionnel sauf les événements :

- `Events` (`IForgeEventSink`) : l'atelier publie des enregistrements `Orkeon.Application.Runs.RunEvent` dont les
  genres sont les constantes de `Orkeon.Constants.Protocol.ForgeEventKinds`. `JsonLinesForgeEventSink` les écrit
  comme le flux `orkeon forge --events jsonl`, **octet pour octet** : un programme (Studio, un front web) qui lit
  ce flux aujourd'hui lit demain la sortie du sink, avec le même protocole (voir
  [le bus d'événements de run](../architecture/run-event-bus.md)).
- `User` (`IForgeUserChannel`) : les questions que pose l'atelier (le message, le blueprint, les dossiers
  proposés, la décision entre options). Un cycle de conception en exige un : sans lui, `ComposeAsync` se termine
  par un `ForgeOutcome` en échec. Adopter l'équipe d'une session reprise (`Adopt`) ne demande rien.
- `Notices` (`IForgeNotices`) et `Terminal` (un `TextWriter`) : avertissements et lignes lisibles.

Le tool garde le rendu terminal et les canaux stdin/stdout.

## Planification

Promouvoir une équipe peut la planifier sur la machine. `ForgeOperatingSystem`
(`ForgeWorkshopOptions.OperatingSystem` ; `ForgeOperatingSystem.Current()` pour la machine du processus)
porte la plateforme, le dossier des unités systemd, une horloge et un `IForgeOsCommands`, seule jointure par
laquelle l'atelier lance `systemctl`, `launchctl` ou `schtasks`.
`ScheduleAsync(teamDirectory, ForgeScheduleAction.Install | Check | Remove, ...)` passe par elle. Un hôte
serveur fournit ses propres `IForgeOsCommands`, ou un qui refuse : l'atelier n'atteint jamais le
planificateur de l'hôte dans son dos.

## La galerie de cas d'usage

`Orkeon.Forge.UseCases` porte `UseCaseCatalog` (les exemples de `examples/usecases.json`, embarqués avec leurs
fichiers de crew et leurs données), `UseCase`, `UseCaseLanguages`, `UseCaseExporter` (copier un cas d'usage
dans un dossier) et `UseCaseSearchEngine`. La recherche classe par le sens avec un modèle d'embeddings local ;
le modèle est une jointure, un `Func<IEmbeddingProvider>` que l'hôte passe au moteur (`UseCaseLocalModel` est le
choix du tool, le modèle BGE-micro sur la machine d'`Orkeon.Tools.Embeddings.Local`). Un hôte sans ce modèle
passe son propre fournisseur, ou aucun et garde la voie par mots-clés.

## Ce qui reste dans le tool

L'analyse des arguments, le rendu terminal, les canaux utilisateur stdin/stdout et
`CliForgeEngineHostFactory` (l'hôte du moteur construit depuis le fichier de réglages) sont dans
`Orkeon.Scripting.Cli`, le tool `orkeon`. La bibliothèque n'a ni console ni lecture de fichier de réglages.

## Manque connu : l'accès fichier

L'accès fichier propre à la bibliothèque (le dossier des sessions, l'extraction du pack d'assistant, l'export de
la galerie) est encore du `System.IO` physique ; l'analyseur VFS est réduit au silence dans le projet, marqué
`TEMP-526`. Tant qu'il ne passe pas par `IFileSystemService`, il ignore les montages et les droits de l'hôte.
Voir [les limites](../reference/limitations.md).
