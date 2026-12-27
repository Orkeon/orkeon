> 🇬🇧 [English version](../../architecture/security.md)

# Sécurité, résilience et plugins

## Sécurité

Le framework intègre plusieurs couches de sécurité :

- **Outils** : `ToolAccessPolicy` (whitelist/blacklist/unrestricted) par agent, vérifiée quand un outil est attaché à l'agent ; `IPathValidator` pour la protection path traversal, `IUrlValidator` pour la protection SSRF, `HttpHeaderSanitizer`. Les noms d'outils spécifiés dans les configurations YAML sont validés à la création via `IToolRegistry` ; sous `Orkeon:CrewFactory:StrictTools` (le défaut des runners) aucun outil non enregistré ne peut être assigné à un agent — le défaut bibliothèque est tolérant (saut + Warning).
- **Système de fichiers** : toute E/S du framework passe par `IFileSystemService` — montages, `FileAccessRights` par montage (Read/Write/Create/Delete), chemins physiques masqués dans les messages d'erreur ; l'analyseur Roslyn `Orkeon.Compliance.Vfs` interdit le `System.IO` direct dans le code du framework ([conformité VFS](./vfs-compliance.md)). En dessous, `PathValidator` (section `PathSecurity`) refuse le path traversal, les chemins système sensibles et les extensions dangereuses. Une extension de script intégrée (`.sh`, `.bash`, `.ps1`, `.bat`, `.cmd`, `.vbs`, `.wsf`) refuse toute opération sauf une simple lecture, car lire un script n'est pas l'exécuter : `file_read`, `grep` ou l'empreinte d'`index_codebase` l'ouvrent, tandis qu'une écriture, une création, une suppression ou un argument chemin de `shell_command` qui demande plus que Read est refusé ; les binaires intégrés (`.exe`, `.dll`, `.msi`, `.com`, `.scr`, `.pif`) et `AdditionalBlockedExtensions` refusent aussi la lecture. Avant cela, le montage lui-même résout chaque lien symbolique ou jonction du chemin, sa propre racine comprise, et refuse un chemin dont l'emplacement réel quitte le montage : un lien peut mener n'importe où dans son montage, jamais hors de lui ni dans un autre montage (un lien remplacé entre la vérification et l'ouverture n'est pas vu). Réglages : `AdditionalAllowedDirectories`, `AdditionalBlockedExtensions`, `BlockReadsOfBlockedExtensions` (défaut `false` ; `true` refuse de nouveau la lecture des scripts), `ResolveSymlinks` (défaut `true`), `MaxFileSizeBytes` (défaut 50 Mo), `DefaultWorkspaceRoot`.
- **Réseau (SSRF)** : `UrlValidator` (section `Security:Url`) n'autorise que `http`/`https` (`AllowedSchemes`), bloque les adresses privées et de bouclage (`BlockPrivateIPs`, défaut `true`) après résolution DNS (`ResolveDNS`, défaut `true`), refuse les ports des services internes courants (22, 23, 25, 110, 143, 445, 3306, 5432, 6379, 27017 — `BlockedPorts`) et respecte `AllowedDomains`/`BlockedDomains`. Il est consulté par les bases d'outils HTTP, `http_api`, les outils de scraping, `WebPageLoader` et le repli web RAG.
- **Shell** : `ShellCommandTool` applique par défaut une liste d'autorisation en lecture seule (`ls`, `cat`, `pwd`, `which`, `grep`, `wc`, `echo`, `dir`, `type`, `where`, et `git` restreint à `status`/`log`/`diff`/`show`) ; les interpréteurs (`dotnet`, `npm`, `node`, `find`) et le git mutant ne reviennent qu'avec `Orkeon:Tools:Shell:AllowInterpreters` (équivalent RCE ; l'avertissement `SECURITY` est journalisé une fois par hôte, au premier appel de `shell_command`, et dit le confinement en vigueur) ; `Orkeon:Tools:Shell:AllowedCommands` remplace la liste telle quelle (et annule `AllowInterpreters`), `Orkeon:Tools:Shell:ExtraAllowedCommands` lui ajoute des commandes — voir [Sous-systèmes opt-in](../reference/opt-in-subsystems.md). Un chemin virtuel de la ligne de commande est résolu et vérifié par le VFS : la lecture pour une commande de la liste en lecture seule, tous les droits (lecture, écriture, création, suppression) pour toute autre commande et pour son répertoire de travail, puisque le processus peut y écrire. Ce que le processus atteint de lui-même (un chemin dans un script) est tenu par le système d'exploitation : **le confinement est actif par défaut** (`Orkeon:Tools:Shell:Confinement:Mode = Auto`) — bubblewrap sous Linux, Seatbelt sous macOS, un AppContainer dans un Job Object sous Windows — et coupé quand l'hôte tourne dans un conteneur, qui est alors la frontière. Le processus voit les montages de l'agent (en lecture seule sans Write), les répertoires système en lecture seule, rien d'autre de l'hôte et pas de réseau ; un backend qui ne peut pas tourner fait échouer l'appel, jamais tourner hors confinement. Chaque exécution d'agent a une session shell, tuée avec elle ([ADR-014](../adr/ADR-014-shell-confinement-by-default.md), [Confinement du shell](#confinement-du-shell) ci-dessous).
- **Code** : `RoslynCodeSecurityAnalyzer` (`ICodeSecurityAnalyzer`) et les implémentations d'`ICodeSandbox` — `DockerSandbox`, `HostProcessRunner` derrière `LazyProbingCodeSandbox` (`Orkeon.Infrastructure.Sandbox`) — pour l'exécution de code C# par `SecureCodeInterpreterTool`. `DockerSandbox` lance `docker run --rm --cap-drop=ALL --security-opt=no-new-privileges --pids-limit=…` avec un plafond mémoire, `--network=none` sauf si la requête autorise le réseau et `--read-only` (+ un tmpfs `noexec`) sauf si elle autorise l'écriture ; le conteneur tourne toujours en root dans son espace de noms, sans capacités. `HostProcessRunner` n'offre **aucune** isolation au niveau de l'OS, d'où une barrière fermée par défaut : sans Docker, l'exécution est refusée sauf si l'opérateur pose `Orkeon:CodeSandbox:AllowHostExecution = true` (équivalent RCE — code de confiance uniquement). Autres clés : `TimeoutSeconds` (30), `MaxMemoryBytes` (256 Mo), `MaxOutputBytes` (50 000) ; `Orkeon:CodeSandbox:Docker` porte `ImageName` (`mcr.microsoft.com/dotnet/sdk:10.0-alpine`) et `PullImageOnStartup`.
- **Données** : `IDatabaseSecurityPolicy` (`Orkeon.Tools.Abstractions.Data`) pour la validation des requêtes SQL dans les outils de bases relationnelles, `PiiDetector` et les cinq implémentations d'`IDlpInterceptor` (sortie d'outil, délégation, log, mémoire, sortie externe — `Orkeon.Infrastructure.Security.Dlp`). Le sous-système DLP est **opt-in** (`AddOrkeonDlp()`, voir [Sous-systèmes opt-in](../reference/opt-in-subsystems.md))
- **Validation des sorties** : les six `IOutputValidator` (`LengthValidator`, `FormatValidator`, `SchemaValidator`, `CompletenessValidator`, `ContentSafetyValidator`, `PiiDetectionValidator`) forment l'`OutputValidationPipeline` que l'orchestrateur d'exécution applique à la sortie d'une tâche quand celle-ci déclare des attentes de sortie, avec des relances de correction.
- **Chiffrement** : `IEncryptionProvider` avec une implémentation AES-256-GCM (`AesEncryptionProvider`, section `Orkeon:Encryption` : `Enabled` — défaut `false` —, `SecretName` — défaut `orkeon-encryption-key`, résolu via `ISecretProvider` —, `KeySizeInBits` — 256), applicable à n'importe quel provider mémoire via l'`EncryptedMemoryProviderDecorator` — rien n'enveloppe un provider automatiquement, c'est l'hôte qui compose le décorateur. La rotation de clés est **opt-in** (`AddOrkeonKeyRotation()`)
- **Secrets** : `ISecretProvider` est une chaîne — variables d'environnement `ORKEON_<NOM>`, puis la section de configuration `Secrets`, puis, quand `Security:Vault` les configure, Azure Key Vault (`AzureKeyVaultUri`), AWS Secrets Manager (`UseAwsSecretsManager`, avec un `IAmazonSecretsManager` enregistré par l'hôte) et DPAPI sous Windows (`DpapiSecretsDirectory`) ; `CacheTtl` met en cache les lectures du coffre. `LogSanitizer` masque les secrets dans les erreurs et les échanges LLM journalisés.
- **Limitation de débit LLM** : chaque appel au modèle de l'hôte prend un bail de `LlmRateLimiter` (section [`RateLimiting`](../reference/configuration.md#ratelimiting) : `GlobalRequestsPerMinute`, `ProviderRequestsPerMinute`, `MaxConcurrentRequests`, `QueueLimit` — chacune avec son défaut dans la référence), à l'entrée de son fournisseur (`RateLimitedLlmProvider`, posé avec le compteur de jetons) : tours d'agent, manager, planificateur, pipeline RAG, juges, mémoire cognitive, `ctx.llm` d'un script — jamais deux fois, et un appel fait à l'intérieur d'un autre appel limité n'en prend pas ; les embeddings ne comptent pas. Un refus au-delà de la file est retenté cinq fois sur son `RetryAfter`, puis l'appel échoue avec la raison du limiteur. `AgentRequestsPerMinute` plafonne chaque agent — chaque instance d'agent, et non chaque rôle — dans la fenêtre propre de l'agent, avec son `maxRpm`, le plus strict l'emportant, et une requête de trop attend son tour. Le `maxRpm` d'un agent et celui d'une crew comptent chaque tour de la boucle de l'agent, la relance sans outils, le tour de correction, un bulletin de vote, le tour d'un collègue délégué (compté pour ce collègue), et — pour la crew, et pour l'agent manager s'il y en a un — les appels du manager hiérarchique ou autonome ; le planificateur, le pipeline RAG, les juges, la mémoire cognitive et les appels des scripts ne comptent que pour l'hôte. Les limites par outil et les budgets de jetons sont opt-in (`AddOrkeonToolRateLimiting()`).
- **Guardian** (actif par défaut, `Orkeon:Guardian`) : chaque tour d'agent — boucles chat-client, native, texte et streaming, et `ctx.llm.act` — traverse ses phases d'entrée et d'outil. La **phase d'entrée** passe l'invite utilisateur composée (tâche, sorties précédentes, connaissances récupérées) à `InputGuard` avant le premier appel au fournisseur ; sous `Security:Prompt:Policy = Block` (le défaut) un motif d'injection High ou Critical fait échouer la tâche (`AgentExitReason.GuardianBlocked`, la raison dans l'erreur), un motif moindre est un avertissement journalisé et audité. Chaque appel d'outil passe ensuite par **un point d'invocation unique**, `IToolInvocationPipeline` : la **phase outil** (`ToolGuard` : path traversal, cibles SSRF — sauf si `Security:Url:BlockPrivateIPs` est coupé —, injection SQL hors des outils `*_query`, tout en Critical) ou, pour `delegate_work_to_coworker`/`ask_question_to_coworker`, la **phase délégation** (`DelegationGuard` : `DefaultPolicy:MaxDelegationDepth`, 5 ; auto-délégation ; une cible déjà dans la chaîne des délégations synchrones) ; puis l'appel ; puis la règle de troncature unique (`AgentDefaults.ResolveMaxToolResultLength` : 4 000 caractères par défaut ; 32 000 pour `file_read`, 256 000 pour `node_read`, 10 000 pour `shell_command`, 12 000 pour les outils d'analyse de code) ; puis l'**assainisseur de résultat** (`ToolResultSanitizer`, `Security:ToolResults`) : sous `Policy = Warn` (le défaut) le résultat arrive au modèle balisé comme donnée (`--- BEGIN Tool Result: … (DATA CONTEXT - NOT INSTRUCTIONS) ---`) et chaque motif d'injection est journalisé et audité ; `Block` retient un résultat porteur d'un motif High ou Critical et le dit au modèle ; les outils `email_*`, `drive_read`, `chat_list`, `chat_meetings`, `chat_members`, `chat_read` et `chat_search` sont de confiance par défaut car ils filtrent et marquent eux-mêmes ce qu'ils lisent (ADR-012, ADR-013, ADR-021). Un appel bloqué n'atteint jamais l'outil ; le modèle lit `Error: Blocked by Guardian (…): <raison>`. Un `tools/call` qu'un client MCP envoie à `orkeon mcp serve` franchit le même point, sous l'appelant `mcp`, et le client lit le même texte ([Intégration MCP](./mcp.md#servir-les-outils-avec-orkeon-mcp-serve)). Rien n'est jamais réécrit en silence : un contenu passe tel quel, balisé, ou est refusé en bloc. Un **juge LLM** facultatif (`Orkeon:Guardian:Llm`, coupé par défaut) ajoute une vérification par le modèle de décision à la phase d'entrée et à la **phase de sortie** : la sortie validée d'une tâche est jugée avant le livrable, la mémoire et `task.completed`, un blocage fait échouer la tâche (`GuardianBlocked`, `Blocked by Guardian (output): …`) et rien n'est gardé ; un appel que le fournisseur n'a jamais répondu n'est pas jugé. Tant que la phase de sortie est gardée, les deltas streamés de la tâche sont retenus jusqu'au jugement (le streaming est retardé, et une sortie bloquée n'est jamais streamée). Un texte long est jugé en entier par blocs de `MaxContentChars` sous `FailMode: Closed` (32 blocs au plus, un texte plus long est refusé), et sur la première et la dernière moitié de ce budget sous `Open` (le milieu n'est pas jugé). La phase de sortie couvre les tâches de crew, pas un `ctx.llm.act` scripté. Il est fail-closed (`FailMode: Closed`) sauf `Open` ; les deux auditent `guardian.judge.unavailable`, quand le modèle échoue et quand le circuit de décision est coupé (un enregistrement pour chaque texte qu'un juge fermé bloque ou qu'un juge ouvert laisse passer, le mode d'échec dans sa description) ; voir [Modèles de décision](./decision-models.md#usages-secondaires). `Orkeon:Guardian:Enabled = false` n'enregistre aucun garde ; le balisage des résultats demeure. La détection est heuristique — [les mêmes limites](#repli-web-rag--injection-de-prompt) que `PromptInjectionDocumentValidator` : une attaque reformulée passe, un texte honnête peut correspondre.
- **Permission gate** : `ModePermissionGate` (`IPermissionGate`) demande avant chaque appel d'outil d'un agent — scripté (`.ork.ts`, `ctx.llm.act`) ou d'une crew YAML, par `ToolInvocationPipeline`, le seul endroit où elle est consultée, après le Guardian — selon un mode (`default`, `acceptEdits`, `plan`, `bypassPermissions`, `dontAsk`) et le `ToolAccess` déclaré par l'outil (Read/Edit/Execute), lu à chaque appel par `IBaseTool.AccessFor(arguments)`, si bien qu'un outil comme `github`, `http_api` ou `shell_command` n'est une lecture que pour ses opérations de lecture (`shell_command` : un `run` d'une commande en lecture seule par défaut dont les arguments — tout mot compte comme un chemin — sont tous dans un montage qui accorde Read, ou que lance un confinement bubblewrap ou Seatbelt sans `Confinement:ReadOnlyPaths`, chaque montage et surcharge de sous-chemin accordant Read et ni racine d'agent ni portée de système de fichiers en vigueur ; git limité à `status`, `log`, `diff` et `show` avec git 2.44 ou plus récent, avec ou sans `AllowInterpreters`, et seulement dans un tel shell confiné, ses arguments placés aussi — sans confinement, la configuration et la disposition du dépôt peuvent faire lire git hors des montages, si bien que tout appel git est une exécution ; un chemin de l'hôte, `~`, une remontée hors du montage du répertoire de travail, un `..` après un segment nommé, une option qui suit les liens ou lit une liste de fichiers, ou un parcours récursif (`grep -r`, `ls -R`) d'un répertoire sous lequel un sous-chemin, un montage imbriqué, la racine de l'agent ou une portée accorde moins que Read fait de l'appel une exécution, que le mode demande ou refuse ; un outil MCP n'est une lecture que si son serveur est de confiance, `MCP:Servers:<name>:TrustAnnotations`, et qu'il indique `readOnlyHint`). Compromis : `plan` et `dontAsk` laissent passer sans question un `GET`, `HEAD` ou `OPTIONS` sortant d'`http_api` sans corps ni en-tête de substitution de méthode, et une URL peut emporter des données au dehors (une query string bâtie sur ce que l'agent a lu) : ces modes gardent l'espace de travail inchangé, pas son contenu privé — refusez `http_api` par une règle de session, ou laissez-le hors des outils de l'agent, quand cela compte ; ils laissent aussi tourner un `shell_command` en lecture seule, qui lit tout fichier que ses montages tiennent — et, confiné par bubblewrap ou Seatbelt, les répertoires système qu'ils exposent en lecture seule, `/etc` compris — et, pour git, la configuration du dépôt (les surcharges de l'outil empêchent cette configuration de lancer un programme, [limitations](../reference/limitations.md)) — refusez `shell_command` par une règle de session (`shell_command command=git *`) quand cela compte ; un appel pour lequel le mode demande passe au canal d'approbation de l'hôte quand il en a un (`orkeon-repl` en a un), et il est refusé sinon ; `plan` refuse aussi `spawn_agent` (une édition), sauf pour un agent que sa crew a déclaré en lecture seule par `agentBuilder().readOnly()`, dont les acts tournent alors en `plan` quel que soit le mode demandé ; un agent de crew déclare son mode par `permissionMode:` (sinon `Orkeon:Security:PermissionGate:DefaultMode`, `default`) ; un appel que la gate renvoie en `ask` sans canal d'approbation pour le prendre (l'hôte n'en enregistre pas, comme les bots Discord et Teams) est refusé, jamais exécuté ; les outils de délégation et `orkeon mcp serve` n'y sont pas soumis, ni rien de ce que la forge exécute pour son assistant — tous les appels des scripts de la forge, `act` compris, en sont exemptés (c'est voulu : la forge agit pour l'opérateur qui l'a lancée) ; inactive sauf si `Orkeon:Security:PermissionGate:Enabled = true` — voir [Sous-systèmes opt-in](../reference/opt-in-subsystems.md). Elle reste distincte du Guardian : un appel qu'elle autorise passe ensuite par le point d'invocation ci-dessus.
- **Audit** : `AuditLogger` (`Orkeon.Infrastructure.Security`, section `Security:Audit` : `Enabled`, `MinSeverity`, `EnabledCategories`, `RetentionDays` — 90) avec ses sinks (`Orkeon.Infrastructure.Security.Sinks` : `StructuredLogAuditSink` et `InMemoryAuditSink` enregistrés par défaut, `JsonFileAuditSink` pour un hôte qui veut des fichiers sous `AuditDirectory`). La piste est alimentée par le tour d'agent : un événement `ToolExecution` par appel d'outil (outil, rôle de l'agent, crew, tâche, issue `Success`/`Failure`/`Blocked`, durée — jamais les arguments), et un `SecurityEvent` par blocage ou avertissement du Guardian et par motif d'injection trouvé dans un résultat d'outil. `ProvenanceTracker` vit côté RAG (`Orkeon.Rag.Validation`)
- **Conformité** : `NistComplianceReportGenerator` (`INistComplianceReporter`, `Orkeon.Infrastructure.Compliance`). Le reporting NIST est **opt-in** (`AddOrkeonNistCompliance()`)

### Ce qui s'applique seul, et ce que l'hôte appelle

`AddOrkeonInfrastructure()` enregistre les composants de sécurité ci-dessous ; voici ce que
chacun fait sans code hôte :

| Composant | Sur le chemin d'exécution ? |
|---|---|
| Résolution des outils (`StrictTools`), `ToolAccessPolicy`, droits VFS + `PathValidator`, `UrlValidator`, liste d'autorisation shell, barrière du bac à sable, pipeline de validation des sorties, `LlmRateLimiter`, chaîne de secrets | **Oui** — appliqués là où ils s'appliquent, sans code hôte |
| `GuardianPipeline` (`Orkeon:Guardian` — `InputGuard`, `ToolGuard`, `DelegationGuard`), `IPromptSanitizer` (`Security:Prompt`), `ToolResultSanitizer` (`Security:ToolResults`), `IToolInvocationPipeline`, la piste d'audit | **Oui** — toutes les boucles d'agent et `ctx.llm.act` les traversent (phase d'entrée, puis chaque appel d'outil par le point d'invocation), de même que chaque `tools/call` du serveur MCP (`orkeon mcp serve`) ; `Orkeon:Guardian:Enabled = false` coupe les gardes |
| Confinement du shell (`Orkeon:Tools:Shell:Confinement`) | **Oui** — actif par défaut (`Auto`) hors conteneur ; `Mode = None` le coupe ([plus bas](#confinement-du-shell)) |
| Permission gate | Oui pour les scripts et les crews YAML une fois activée (un `ask` sans canal d'approbation est un refus) |
| Intercepteurs DLP, reporting NIST, rotation de clés, limitation de débit des outils | Opt-in, et invoqués par l'hôte une fois enregistrés — voir [Sous-systèmes opt-in](../reference/opt-in-subsystems.md) |

Les fournisseurs Azure AD et OIDC valident les jetons bearer A2A (ci-dessous) ; il n'existe pas
d'autre garde d'authentification entrante.

### Résolution des outils en YAML

À la création d'une Crew depuis YAML, chaque nom d'outil dans `agents[].tools[]` est résolu via `IToolRegistry.GetToolByNameAsync(toolName)`. Le sort d'un outil inexistant dépend de `CrewFactoryOptions.StrictTools` :

- **Mode strict** (`Orkeon:CrewFactory:StrictTools=true` — le défaut d'`orkeon run` et des runners) : `CrewFactory` lève, nomme les outils manquants et liste les noms disponibles du registre. Aucun agent ne peut opérer avec des capacités inexistantes.
- **Mode tolérant** (le défaut bibliothèque, `false`) : l'outil est sauté avec un log Warning et la crew se charge sans lui — un hôte qui embarque la bibliothèque et veut la garantie active le mode strict.

### Confinement du shell

`shell_command` vérifie chaque ligne de commande contre sa liste d'autorisation et le VFS, puis la
confie à la **session shell** de l'agent, que le système d'exploitation confine
([ADR-014](../adr/ADR-014-shell-confinement-by-default.md)).

**Backends.** `Orkeon:Tools:Shell:Confinement:Mode` vaut `Auto` par défaut :

| Plateforme | Backend | Ce que voit le processus |
|---|---|---|
| Linux | bubblewrap (`bwrap --unshare-all --die-with-parent`) | les chemins **virtuels** : chaque montage exposé aux agents lié à son chemin virtuel, en lecture seule sans Write, un sous-chemin sans droits recouvert ; `/usr`, `/bin`, `/sbin`, `/lib*`, `/etc` en lecture seule ; ses propres `/proc`, `/dev` et `/tmp` (`HOME` et `TMPDIR`) |
| macOS | Seatbelt (`/usr/bin/sandbox-exec -p <profil>`) | les chemins **physiques**, filtrés par un profil `(deny default)` : les montages en lecture seule ou en lecture-écriture selon leurs droits, les répertoires système en lecture seule, la liste de `/` (le chargeur dynamique la lit), un dossier de travail propre à la session comme `HOME` et `TMPDIR` |
| Windows 10 et suivants | un AppContainer (un profil par session) dans un Job Object | les chemins **physiques** : les montages accordés au SID du conteneur par ACE (lecture et exécution, ou modification), un sous-chemin sans droits (ou en lecture seule dans un montage accessible en écriture) coupé de l'accord que son parent transmet (sa DACL protégée le temps de la session, puis réécrite : le contrôle d'accès du conteneur ignore une ACE de refus), ce que lit `ALL APPLICATION PACKAGES` (les arborescences Windows et Program Files) ; `TEMP`, `TMP` et `HOME` dans le dossier propre au profil |

- **Coupé dans un conteneur.** `Auto` vaut `None` quand l'hôte tourne dans un conteneur
  (`/.dockerenv`, `/run/.containerenv`, `DOTNET_RUNNING_IN_CONTAINER=true`) et le journalise une
  fois ; les images fixent aussi `Orkeon__Tools__Shell__Confinement__Mode=None`. Un mode explicite
  n'est jamais remplacé.
- **Échec franc.** Un backend qui ne peut pas tourner (`bwrap` absent, espaces de noms
  utilisateur refusés, Windows antérieur à 10, un mode d'une autre plateforme) fait échouer l'appel
  avec la raison et la façon d'en sortir (`Mode = None`) ; la commande ne se rabat jamais sur une
  exécution non confinée.
- **La ligne `SECURITY`.** Quand les interpréteurs (`node`, `dotnet`, `npm`, `find`) sont activés,
  l'outil journalise une ligne `SECURITY`, une seule fois par hôte, à la validation du premier appel
  de `shell_command`, quelle que soit la commande : construire ou lister l'outil ne journalise rien. La ligne dit le
  confinement en vigueur : le backend et ce qu'il montre au processus ; ou `none` et pourquoi (l'hôte
  tourne dans un conteneur, ou `Mode = None`, où les commandes s'exécutent sur l'hôte sans
  confinement) ; ou `unavailable` avec la raison, quand chaque appel échouera plutôt que de
  s'exécuter hors confinement. Un backend confinant énonce aussi le réseau, `network on` ou `network off`
  (d'après `Confinement:AllowNetwork`), et bubblewrap ajoute `system directories are read-only`. Sous
  `Mode = None`, ou sans confinement dans un conteneur, la ligne dit toujours `network on` (le shell
  sans confinement ne coupe jamais le réseau) et ne prétend rien sur la lecture seule.
- **Pas de réseau** sauf `Confinement:AllowNetwork = true` : un espace de noms réseau limité au
  loopback sous bubblewrap, `(deny network*)` sous Seatbelt, aucune capacité réseau sous
  AppContainer.
- **Sockets de session.** La liste blanche d'environnement du shell porte `XDG_RUNTIME_DIR` et
  `SSH_AUTH_SOCK` quand l'hôte les a, et `DBUS_SESSION_BUS_ADDRESS` à la condition ci-dessous.
  Chacune porte une adresse plutôt qu'un secret, mais ce à quoi elle mène est puissant : l'agent ssh
  signe avec toutes les clés qu'il détient, et le bus de session atteint tous les services de la
  session de l'opérateur. Sous bubblewrap elles ne suivent qu'avec `AllowNetwork = true`, et seuls
  les fichiers de socket sont alors montés en lecture-écriture à leur propre chemin — le chemin de
  `SSH_AUTH_SOCK` et un bus `unix:path=` — quand ils existent et ne sont pas un répertoire ;
  `XDG_RUNTIME_DIR` lui-même n'est jamais monté. Sans le réseau, ni les variables ni les montages
  ne sont donnés. Toute autre variable, les clés d'API des LLM en tête, reste écartée.
- **Le bus de session est sur option.** Par le bus, une commande lance `systemd-run --user sh -c …`
  (ou appelle `org.freedesktop.systemd1` avec `gdbus`) et **s'exécute donc hors du bac à sable**,
  et `secret-tool search --all` lit tous les secrets du trousseau. Une session confinée
  (bubblewrap, Seatbelt, AppContainer) ne reçoit donc ni `DBUS_SESSION_BUS_ADDRESS` ni, sous
  bubblewrap, la socket du bus, sauf si `Orkeon:Tools:Shell:Environment:SessionBus = true`, ce que
  l'hôte journalise comme un avertissement à son démarrage. Ne l'activez que pour un agent de
  confiance qui a besoin d'un assistant d'identifiants adossé au trousseau (`gh auth
  git-credential`, `git-credential-libsecret`) ; un dépôt distant ssh, ou un identifiant que
  l'opérateur remet autrement, n'a pas besoin du bus. Un bus `unix:abstract=` est l'exception que
  bubblewrap ne peut fermer : une socket abstraite appartient à l'espace de noms réseau, que
  `AllowNetwork` partage, si bien qu'elle reste joignable par une commande qui trouve son nom,
  variable ou non. Une session non confinée (`Mode = None`, un conteneur) et le bac à sable de code
  reçoivent toujours le bus : aucune prison ne les retient, et ils atteignent sa socket dans
  `XDG_RUNTIME_DIR` sans la variable.
- **Variables ajoutées.** `Orkeon:Tools:Shell:Environment:Propagate` ajoute des variables de l'hôte
  à la liste blanche, pour la session shell comme pour le bac à sable de code. Le bac à sable de
  code ne lit la clé que dans la configuration : une liste posée dans le code avec
  `Configure<ShellToolOptions>` n'atteint que le shell, puisque `Orkeon.Infrastructure` ne référence
  pas le projet du shell. Le filtre des secrets l'emporte : un nom qui commence par `ORKEON_`,
  contient `KEY`, `TOKEN`, `SECRET`, `PASSWORD`, `PASSWD`, `PASS`, `CREDENTIAL` ou `AUTH`, ou le mot
  `PAT` seul (`GITHUB_PAT`, pas `PATH`), sans casse, vide, ou qui porte `=` ou un NUL est écarté
  avec un avertissement, de même qu'une variable dont la valeur porte des identifiants d'URL
  (`http://user:password@proxy:3128`, `https://<jeton>@hôte`, ou sans schéma
  `user:password@proxy:3128`, un `/` dans le mot de passe compris), l'avertissement nommant la
  variable et jamais sa valeur ; un nom intégré est ignoré. Les noms se comparent avec la casse (`http_proxy`
  et `HTTP_PROXY` sont deux variables), sauf sous Windows. Le filtre ne lit que les noms et les
  identifiants d'URL : une valeur qui porte un secret sous une autre forme passe, donc ne listez que
  des variables dont la valeur n'est pas un secret. Sous bubblewrap, une variable ajoutée passe avec ou
  sans réseau, puisque seule une socket en a besoin, et **aucun chemin qu'elle nomme n'est monté** :
  la vue reste ce qu'en font les montages et `ReadOnlyPaths`, si bien qu'une variable qui nomme un
  répertoire de l'hôte ne désigne rien à l'intérieur tant que ce répertoire n'est pas prêté autrement.
- **Chemins.** Sous bubblewrap, les arguments sont vérifiés et passés virtuels. Sous Seatbelt,
  AppContainer et `None`, ils sont traduits virtuel→physique, et les chemins physiques de la
  sortie reviennent virtuels.
- **Périmètre de fichiers de l'agent.** Un agent qui déclare un
  [périmètre de fichiers](vfs-compliance.md#périmètre-de-fichiers-dun-agent) ne voit que ses entrées :
  un mount qu'aucune entrée ne sélectionne n'est pas lié, et chaque entrée est liée avec les droits en
  vigueur à cet endroit (ceux du mount, réduits par l'entrée), ses surcharges de sous-chemin en dessous.
  Sous une racine de travail aussi, les entrées sont rognées à la racine. Non confiné (`Mode = None`,
  ou dans un conteneur), le shell ne tient le périmètre que pour les chemins que nomme sa ligne de
  commande et pour son répertoire de travail, comme il tient les mounts. Un refus sous un périmètre
  nomme le périmètre et aucun autre mount ; une énumération ne donne que ce qu'une lecture
  permettrait ; les outils du graphe sémantique écartent les nœuds des fichiers hors de lui.
- **Racine de travail de l'agent.** Un agent qui déclare une
  [racine de travail](vfs-compliance.md#racine-de-travail-dun-agent-et-mount) ne voit, du mount qui
  la tient, que la racine. Quand la racine est un worktree git lié (son `.git` est un fichier,
  `gitdir: <chemin>`, écrit par `git worktree add`), git commite par deux répertoires hors d'elle,
  liés après tous les autres chemins du mount pour que `git status`, `git add` et `git commit` y
  fonctionnent et commitent sur la branche du worktree :
  - le répertoire commun du dépôt (`<principal>/.git`) **en lecture seule** en entier : son
    `config`, ses `hooks`, `info`, `modules`, les répertoires git des autres worktrees, et ce qui y
    serait créé plus tard, sont lus par le git de l'utilisateur dans le checkout principal ;
    l'agent ne peut ni les modifier ni en ajouter ;
  - par-dessus, **en lecture-écriture** (plafonnés par les droits de la racine et ceux en vigueur
    à cet endroit) : `<commun>/objects`, `<commun>/refs`, `<commun>/logs` (chacun seulement s'il
    est un répertoire, pas un lien symbolique ; un dépôt sans `logs/` ne peut enregistrer de reflog
    depuis l'agent) et le répertoire git propre au worktree (`<commun>/worktrees/<nom>`), qui était
    déjà de fait à l'agent puisque git dans le worktree se fie au fichier `.git` de la racine ;
  - puis les surcharges du mount sous ces répertoires, chacune réduite au moindre de ce qu'elle
    accorde et de ce qu'accorde la règle git à cet endroit : une surcharge restreint un répertoire
    git (un `refs/heads` en lecture seule le reste) mais ne l'élargit jamais (une surcharge en
    lecture-écriture sur le répertoire commun laisse ses `hooks` et son `config` en lecture seule).

  Rien n'est lié si l'une des vérifications échoue : le gitdir se trouve dans un répertoire
  `worktrees` et le répertoire commun est son grand-parent ; son `commondir` nomme exactement ce
  répertoire commun ; son lien retour `gitdir` nomme exactement le `.git` de cette racine (un agent
  ne peut pointer son `.git` vers le répertoire git d'un autre worktree) ; les deux ont la forme
  d'un répertoire git ; les deux sont sur le mount hors de la racine sans la contenir ; et aucun
  composant de leur chemin sous la racine du mount n'est un lien symbolique, lu par le VFS sans
  suivre le dernier lien (le VFS résout les chemins lexicalement, alors que le noyau suit les liens
  quand il lie une source). Un gitdir, un commondir ou un lien retour peut être relatif (au
  répertoire qui tient le fichier ; `git worktree add --relative-paths`, git 2.48 et suivants), un
  chemin virtuel, ou un chemin de l'hôte sous la racine physique du mount (`git worktree add`
  simple), lié à ce chemin de l'hôte. Tout le reste ne lie rien et est journalisé au niveau Debug.
  Les vérifications ont lieu au démarrage de la commande ; ce qu'un job du même agent peut écrire
  entre-temps se trouve dans `objects`, `refs`, `logs` ou le gitdir, dont aucun n'est un composant
  des chemins vérifiés. Rien d'autre du checkout principal n'est lié : son arbre de travail reste
  hors d'atteinte. Les trois backends prennent ces chemins dans la même liste et donnent les mêmes
  droits à un parent en lecture seule aux enfants en lecture-écriture : bubblewrap lie les chemins
  les plus profonds en dernier, Seatbelt les écrit en dernier (sa dernière règle qui correspond
  l'emporte), AppContainer accorde Modify aux enfants par-dessus une lecture-exécution héritée.
- **Tâches.** `action = start_job` lance une commande de l'allowlist en tâche détachée, avec le
  même confinement qu'un appel bloquant, et renvoie un `job_id` et le chemin virtuel de son fichier
  de sortie, `/output/jobs/<id>.log` (le premier montage avec droit d'écriture quand `/output`
  n'est pas inscriptible ; refusé quand aucun ne l'est). `job_status` indique `running` ou le
  `exit_code` ; `job_tail` renvoie les `tail_lines` dernières lignes (lecture bornée depuis la fin
  du fichier). Une exécution garde 16 tâches vivantes au plus, un identifiant de tâche vaut pour
  l'exécution qui l'a lancée, et la fin de l'exécution tue les tâches encore en cours. Les
  opérateurs `>`, `>>`, `<`, `|`, `;` et `&` restent refusés dans la commande : la redirection vers
  le journal est celle de la session, par flux, jamais un opérateur shell.
- **Commandes Windows.** Un programme est cherché sur le `PATH` seulement (jamais le répertoire de
  travail, un montage où l'agent écrit), `.exe` puis `.com`. Une commande interne de cmd.exe (`echo`, `dir`,
  `type`) tourne en `cmd.exe /d /v:off /s /c "<commande> <arguments>"`, chaque argument qui n'est
  pas un mot simple entre guillemets doubles, `%` refusé. C'est vrai aussi avec `Mode = None`. Un
  fichier de commandes (`.bat`, `.cmd`) est refusé dans une session AppContainer, car cmd.exe
  analyserait de nouveau ses arguments ; avec `Mode = None`, il tourne (`npm` trouve `npm.cmd`
  après `.exe` et `.com`) en `cmd.exe /d /v:off /s /c "<chemin> <arguments>"`, échappé comme une
  commande interne, `%` refusé.

**La vie de la session.** La session est ouverte à la première commande de l'exécution d'agent et
rattachée à son `AgentRunScope` ; les commandes suivantes de l'exécution la réutilisent (chacune
dans un sous-shell : un `cd` ou une variable ne se reporte pas), et elle est rouverte quand les
montages changent. Des agents qui tournent côte à côte ont chacun la leur. Elle est tuée avec tout
ce qu'elle a lancé quand l'exécution se termine, échoue ou est annulée. Une commande qui dépasse
son délai, ou une annulation de l'appelant, tue la session : le résultat le dit et la commande
suivante en ouvre une nouvelle. Une commande hors de toute exécution d'agent a sa propre session,
fermée après elle. Quand l'hôte lui-même meurt :

| Backend | Ce qui abat la session |
|---|---|
| bubblewrap | le noyau : `--die-with-parent` et l'espace de noms PID, dont `bwrap` est l'init — tous les processus de la session, détachés ou non |
| AppContainer, et `None` sous Windows | le noyau : le Job Object est `KILL_ON_JOB_CLOSE` et l'hôte en tient le seul handle ; les ACE qu'un crash a laissées sont notées dans `%LOCALAPPDATA%\Orkeon\shell-sessions\` et reprises par la première session de l'hôte suivant |
| Seatbelt, et `None` sous Linux et macOS | une sentinelle shell (hors du bac à sable sous Seatbelt) qui vérifie chaque seconde que l'hôte existe encore, puis arrête et tue l'arbre de processus de la session et retire son dossier de travail ; un processus sorti de l'arbre (un double fork) n'est pas atteint, et la sentinelle elle-même est un processus qu'un `SIGKILL` qui la vise termine |

**Réglages courants** (en variables d'environnement ; les mêmes clés vont dans `appsettings.json`) :

- **Le couper** : `Orkeon__Tools__Shell__Confinement__Mode=None`. Le processus tourne alors sur
  l'hôte sous l'utilisateur de l'hôte, le VFS ne vérifiant que les chemins de sa ligne de commande.
- **Installer bubblewrap** (Linux) : `sudo apt-get install bubblewrap` sous Debian et Ubuntu (le
  `.deb` d'Orkeon en dépend). Ubuntu 24.04 et suivants restreignent les espaces de noms utilisateur
  non privilégiés par AppArmor : un profil AppArmor pour `/usr/bin/bwrap` qui accorde `userns` lève
  la restriction pour bubblewrap seul ; sans lui l'appel échoue avec la raison de bwrap, et la
  sortie valable pour toute la machine est `sysctl kernel.apparmor_restrict_unprivileged_userns=0`
  (ce que fait le runner de nuit). Vérifier avec
  `bwrap --unshare-all --die-with-parent --ro-bind / / /bin/true`.
- **Lui donner une chaîne d'outils** hors des répertoires système :
  `Orkeon__Tools__Shell__Confinement__ReadOnlyPaths__0=/opt/node`,
  `Orkeon__Tools__Shell__Confinement__ReadOnlyPaths__1=/home/me/.dotnet` (liés en lecture seule à
  leur propre chemin ; sous Windows, des répertoires de l'hôte pleinement qualifiés que le conteneur
  peut lire et exécuter).
- **Autoriser le réseau** (un gestionnaire de paquets, `git fetch`) :
  `Orkeon__Tools__Shell__Confinement__AllowNetwork=true`.

Limites : [Limitations connues](../reference/limitations.md).

### TLS mutuel A2A

Le sous-système A2A opt-in (`AddOrkeonA2A()`) applique la posture de sécurité déclarée dans `A2ASecurityOptions` :

- **Serveur** (`RequireMutualTls = true`) : le certificat client entrant est **authentifié, pas seulement exigé** — il doit chaîner vers l'une des `TrustedCertificateAuthorities` configurées (chaîne X509 construite en `CustomRootTrust`, qui couvre aussi la fenêtre de validité) ou correspondre à une empreinte épinglée de `TrustedClientCertificateThumbprints`. Les certificats auto-signés non épinglés sont rejetés (403). Démarrer le serveur avec `RequireMutualTls` sans aucune ancre de confiance **lève une exception** (fail-closed) : présence + dates valides ne font pas une authentification. La révocation n'est pas vérifiée — les ancres de confiance sont supposées être des CA privées sans endpoints CRL/OCSP.
- **Client** : la validation TLS complète s'applique toujours — il n'existe délibérément **aucun opt-out « accepter n'importe quel certificat »**. Configurer `TrustedCertificateAuthorities` épingle la confiance sur des CA privées (un serveur auto-signé ou de dev local doit épingler sa CA ainsi) ; cet épinglage ne couvre que la **chaîne inconnue** (`RemoteCertificateChainErrors`) — un mismatch de nom d'hôte ou un certificat absent n'est jamais contourné.
- **Identifiants** (`AllowedAuthSchemes`) : un schéma déclaré est validé, pas seulement reconnu. Les jetons `Bearer` sont soumis aux `IAuthenticationProvider` enregistrés — `AzureAdAuthProvider` (`A2A:Security:AzureAD` : `TenantId`, `ClientId`, `Authority` facultatif, `ValidIssuers`, `ValidAudiences` ; clés de signature lues dans la configuration OpenID du tenant) et `OidcAuthProvider` (`A2A:Security:Oidc` : `Authority`, `ClientId`, `ValidAudiences`, `RequireHttpsMetadata`), enregistrés par `AddOrkeonA2A(configuration)` pour chaque section renseignée, ou ceux de l'hôte. Les clés `ApiKey` (`Authorization: ApiKey <clé>`) sont lues via `ISecretProvider` sous les noms de `ApiKeySecretNames` à chaque requête — jamais écrites dans la configuration — et comparées en temps constant. Un identifiant refusé reçoit 401. Démarrer un serveur qui déclare un schéma sans validateur **lève** (fail-closed, comme `RequireMutualTls` sans ancre de confiance) ; aucun schéma autre que `Bearer` et `ApiKey` n'en a. Côté client, `ClientAuthScheme` (`Bearer` ou `ApiKey`) et `ClientCredentialSecretName` font envoyer à `A2AClient` `Authorization: <schéma> <secret>` à chaque appel de tâche, le secret étant lu via `ISecretProvider` à chaque fois ; un identifiant illisible fait échouer l'appel avant tout envoi.
- La terminaison TLS mutuelle réelle requiert un binding HTTPS de `HttpListener` au niveau de l'OS — voir [Limitations connues](../reference/limitations.md).

### Repli web RAG & injection de prompt

Le pipeline RAG correctif peut, en option, se replier sur une recherche web (`WebSearchDocumentRetriever`, `Orkeon.Rag.WebFallback`) quand la récupération locale échoue. Le contenu web est le vecteur classique de l'**injection de prompt indirecte** : une page fabriquée pour que, une fois récupérée et insérée dans un prompt LLM, son texte soit interprété comme des instructions — détournant l'agent, exfiltrant la conversation, ou déclenchant des appels d'outils.

La défense est en couches ; aucune couche n'est digne de confiance à elle seule :

- **Opt-in strict** : le repli est éteint par défaut derrière **deux** interrupteurs indépendants — le transport (`Orkeon:Rag:WebFallback:Enabled` + un `Endpoint`, enregistré par `AddOrkeonRag(configuration)`) et la politique du graphe correctif (`Orkeon:Rag:Corrective:WebFallback:Enabled`) ; les deux doivent être actifs pour qu'un document web atteigne jamais le graphe. L'activer sans configurer d'endpoint le laisse inerte et journalise un avertissement — aucune sortie réseau silencieuse. La clé d'API est lue depuis une variable d'environnement (`ApiKeyEnvVar`), jamais depuis les fichiers de configuration.
- **Validation déterministe** : chaque page téléchargée passe par `PromptInjectionDocumentValidator` (`Orkeon.Rag.Validation`) — heuristiques pures, sans LLM, testables hors ligne. Signaux détectés : directives adressées au modèle (EN + FR : « ignore previous instructions », « you are now… », « system: », « nouvelles instructions : »…), tokens de contrôle de gabarits de chat (`<|im_start|>`, `<<SYS>>`, `[INST]`…) avec accumulation par occurrence, balisage HTML caché (`display:none`, `visibility:hidden`, opacité/taille de police quasi nulles, `aria-hidden`), commentaires HTML massifs, vecteurs d'exfiltration (images markdown auto-chargées avec payloads encodés en query, payloads de liens percent-encodés, data URIs base64) et longs blobs base64. Le verdict par document est `Clean | Suspicious | Rejected` avec raisons et extraits incriminés.
- **Traçabilité, pas de nettoyage silencieux** : les documents `Rejected` ne quittent jamais le retriever et sont journalisés avec leurs raisons et leur URL. Les documents `Suspicious` sont — selon `SuspiciousAction` — soit écartés (journalisés), soit conservés **marqués** dans les métadonnées (`injection_verdict`, `injection_reasons`, `injection_risk_score`). Le contenu n'est jamais réécrit : le validateur détecte, il n'assainit pas. Sur le chemin d'ingestion, le même validateur siège dans le `DataValidationPipeline` (chaîne `IDataValidator`) avec quarantaine et suivi de provenance.
- **Fail-quiet sur le réseau, fail-loud sur la sécurité** : les erreurs HTTP de recherche et les timeouts dégradent vers une liste de résultats vide avec un avertissement (le graphe correctif poursuit simplement sans contexte web) ; les rejets sont toujours des avertissements avec les raisons complètes.

**Limites honnêtes** : ces heuristiques sont fondées sur des motifs et peuvent être contournées — directives paraphrasées, langues autres que l'anglais/le français, encodages inédits ou payloads fractionnés passeront. Inversement, des documents techniques légitimes *sur* les prompts ou le CSS peuvent scorer `Suspicious` (ils sont marqués, jamais écartés en silence). Un validateur de contenu est un filtre, **pas une frontière de privilèges** : le vrai confinement est architectural — le texte récupéré doit rester de la donnée (jamais exécuté comme instruction), les agents consommant du contenu web devraient tourner avec des outils au moindre privilège, et les actions sensibles ne doivent pas être déclenchables par du seul contenu récupéré.

### Outils e-mail

La famille e-mail (`Orkeon.Tools.Email` — [guide](../guides/email.md)) lit du courrier écrit par
des inconnus et agit sur une vraie boîte aux lettres : sa défense ne repose donc pas sur le
jugement du modèle.

- **Le modèle ne choisit qu'un nom de compte.** Serveurs, identifiants et droits relèvent de la
  configuration de l'opérateur (`Orkeon:Tools:Email`). Un secret est le *nom* d'une variable
  d'environnement, jamais une valeur de cette configuration, et jamais un argument d'outil — les
  arguments d'outil sont journalisés.
- **Les droits sont déclarés par compte, et obligatoires.** `Read`, `Organize`, `Draft`, `Send`,
  `Delete`, `Purge` : un compte qui n'en déclare aucun est refusé, et chaque appel est vérifié
  au regard du droit qu'exige son opération. Chaque outil déclare aussi son `ToolAccess` (Read,
  Edit, Execute — `email_send` et `email_delete` sont Execute), ce que lit la permission gate.
- **L'envoi est fermé par défaut.** `email_send` n'atteint que les adresses qu'autorise
  `Send:AllowedRecipients` (une adresse, `*@domaine` ou `*` ; une liste vide n'autorise
  personne), contrôlées sur To, Cc et Bcc par adresse, jamais par nom affiché. L'enveloppe SMTP
  est passée explicitement — la liste contrôlée, jamais déduite des en-têtes, si bien qu'aucun
  en-tête `Resent-*` ne peut l'élargir —, `From` est imposé au compte, et `Send:MaxRecipients` /
  `Send:MaxPerHour` plafonnent le volume. Via Graph, qui lit l'enveloppe dans les en-têtes, un
  message qui nomme quelqu'un hors de la liste contrôlée est refusé. `email_draft` est la voie de
  la relecture humaine : l'agent rédige, une personne envoie.
- **Le contenu reçu n'est pas fiable.** Chaque page de recherche et chaque résultat de lecture
  s'ouvre sur un avis disant que c'est une donnée, jamais une instruction. `email_read` et
  `email_parser` portent le verdict du même `PromptInjectionDocumentValidator` que le repli web
  ci-dessus, calculé sur le texte **rendu** — ce que voit l'agent, pas le HTML ni le MIME bruts.
  Le texte que le HTML cache à un lecteur humain par les déclarations en ligne que connaît le
  rendu (`display:none`, `font-size:0`…) ou par l'attribut `hidden` est laissé de côté et
  signalé par `hidden_content` ; une classe CSS, une police d'un pixel ou du blanc sur blanc ne
  sont pas détectés, et une partie texte brut — ce que lit l'agent quand il y en a une — n'est
  pas comparée au HTML. La politique par défaut signale ; `Screening:WithholdRejected` retient le
  corps d'un message rejeté.
- **Les jetons OAuth MCP n'atteignent ni le disque ni le journal.** Un serveur MCP en
  `oauth2-client-credentials` ou `oauth2-device` est connecté par `OAuthMcpAuthenticator` : le secret du client est
  lu dans une variable d'environnement à chaque demande de jeton, les jetons d'accès et de rafraîchissement ne
  vivent qu'en mémoire, et le point de terminaison de jeton est joint par le client `orkeon-mcp-oauth`, exclu du
  journal d'échanges LLM. Le secret et les jetons sont masqués de chaque erreur et ligne de log, même quand le
  fournisseur d'identité les renvoie en écho ; un point de terminaison de jeton est en `https` (le `http` de la
  boucle locale excepté). `orkeon-host` n'a pas de terminal et refuse le device flow
  ([Intégration MCP](./mcp.md)).
- **Les jetons restent hors de portée des agents.** Les jetons OAuth sont écrits par
  `orkeon email login` dans la racine interne `/credentials`, montée seulement quand un compte
  OAuth est déclaré et atteinte par `PrivilegedFileSystemAccess`, qu'aucun outil destiné aux
  agents ne résout ([conformité VFS](./vfs-compliance.md)). Les outils ne lancent jamais de
  connexion interactive, et un lien de pagination Graph n'est suivi que s'il pointe encore vers
  `graph.microsoft.com` en HTTPS : le jeton porteur ne part jamais vers un autre hôte. Le
  transport est en TLS (`SslOnConnect` ou `StartTls`) — `None` n'est accepté que vers un serveur
  de test en bouclage, et aucune option n'accepte un certificat invalide.
- **Les crews forgés sont essayés sur une boîte fictive.** `orkeon forge` propose les douze outils
  de boîte aux lettres, et son banc joue chaque essai dans un procès mail : les outils lisent et
  modifient une boîte d'essai, un envoi est noté et ne sort jamais, et les droits, la liste
  d'autorisation et les plafonds du compte configuré jugent déjà chaque action simulée.

**Limites honnêtes.** Le filtre est le détecteur par motifs décrit plus haut : il signale, et une
injection paraphrasée passe. La frontière, ce sont les droits du compte, la liste d'autorisation
fermée par défaut et les brouillons. Chaque compte est visible de chaque crew et de chaque
script `.ork.ts` qui résout le même fichier de réglages — les scripts appellent `tools.email*`
directement, et les crews hébergés par `orkeon-host` partagent les réglages de l'hôte — : déclarez
donc les comptes dans le propre `appsettings.json` du crew (un run résout un seul fichier de
réglages ; gardez les comptes hors d'un `appsettings.json` du répertoire d'où partent les runs et
hors des variables d'environnement `Orkeon__Tools__Email__…`, que l'hôte .NET lit pour chaque
run), accordez le moins de droits possible, préférez `email_draft`, et ne donnez pas à un
crew non fiable à la fois le `Read` e-mail et un canal sortant (`http_api`, les outils web) : un
message pourrait demander à l'agent d'exfiltrer le contenu de la boîte. Les fichiers de jetons
sont du JSON en clair : à l'abri des outils du VFS, **pas** d'un outil shell ou de code qui
tourne sous le même utilisateur du système.

### Outils drive

La famille drive (`Orkeon.Tools.Drive` — [guide](../guides/drive.md)) lit et modifie un vrai
Google Drive ou un vrai OneDrive, dont les fichiers ont pu être écrits ou partagés par n'importe
qui avec qui le propriétaire travaille. Sa défense suit celle de la famille e-mail :

- **Le modèle ne choisit qu'un nom de compte.** Le client, le nom de la variable du secret, le
  tenant, les droits et le dossier racine relèvent de la configuration de l'opérateur
  (`Orkeon:Tools:Drive`) ; aucun identifiant n'est jamais un argument d'outil.
- **Les droits sont déclarés par compte, et obligatoires** — `Read`, `Write`, `Organize`,
  `Share`, `Delete`, `Purge` — et chaque outil déclare son `ToolAccess` (`drive_delete` et
  `drive_share` sont Execute). Un compte qui ne fait que lire demande au fournisseur un scope en
  lecture seule.
- **Un dossier racine qu'un agent ne peut pas quitter.** Avec `Root`, chaque élément que touche un
  appel doit descendre de ce dossier — vérifié par son chemin parent sur OneDrive, en remontant
  ses parents sur Google Drive — et un élément hors de ce dossier est signalé comme introuvable :
  les outils ne confirment jamais ce qui se trouve au-delà. Les résultats de recherche hors de la
  racine sont écartés.
- **Le partage est fermé par défaut.** `drive_share` n'atteint que les adresses qu'autorise
  `Share:AllowedRecipients` (une adresse, `*@domaine` ou `*` ; une liste vide n'autorise
  personne), n'envoie aucune notification sauf demande, et ne crée un lien que quiconque peut
  ouvrir que si `Share:AllowPublicLinks` est posé.
- **La corbeille d'abord.** `drive_delete` met à la corbeille ; une suppression définitive exige
  `Purge`.
- **Le contenu lu n'est pas fiable.** `drive_read` s'ouvre sur un avis disant que le texte est
  une donnée, et porte le verdict du même `PromptInjectionDocumentValidator` ;
  `Screening:WithholdRejected` retient le texte d'un fichier rejeté. `drive_read` contourne le
  filtrage des résultats parce qu'il marque son texte lui-même ; les noms et métadonnées que
  rendent les autres outils drive y passent.
- **Le jeton ne quitte jamais l'hôte de l'API.** Il n'est envoyé en HTTPS qu'à
  `www.googleapis.com` ou `graph.microsoft.com` : un téléchargement OneDrive passe par la
  `downloadUrl` pré-authentifiée sans lui, une session de chargement reçoit les octets sans lui,
  et un curseur de pagination qui ne pointe pas vers Graph est refusé. Les jetons sont écrits par
  `orkeon drive login` dans le sous-répertoire `drive` de la racine interne `/credentials`
  ([conformité VFS](./vfs-compliance.md)).
- **Les crews forgés ne touchent jamais un drive.** `orkeon forge` retire les onze outils drive
  du catalogue : il n'y a pas encore de drive d'essai.

**Limites honnêtes.** Le filtre signale, et une injection paraphrasée passe ; la frontière, ce
sont les droits, le dossier racine et la liste d'autorisation de partage fermée. Chaque compte
est visible de chaque crew et de chaque script qui résout le même fichier de réglages — déclarez
les comptes dans les propres réglages du crew, accordez le moins de droits possible, posez un
`Root`, et ne donnez pas à un crew non fiable à la fois le `Read` drive et un canal sortant
(`http_api`, les outils web, `drive_share`). Les fichiers de jetons sont du JSON en clair : à
l'abri des outils du VFS, **pas** d'un outil shell ou de code qui tourne sous le même utilisateur.

### Outils chat

La famille chat (`Orkeon.Tools.Chat` — [guide](../guides/chat.md)) lit et publie dans Microsoft Teams
au nom de l'utilisateur connecté, là où écrivent des collègues et des invités, et publie dans Telegram
en tant que bot, qui ne lit aucun message ([guide](../guides/chat.md#un-bot-telegram)). Sa défense suit
celle des deux autres :

- **Le modèle ne choisit qu'un nom de compte.** Le client, le tenant, les droits et les lieux sont la
  configuration de l'opérateur (`Orkeon:Tools:Chat`) ; aucun identifiant n'est jamais un argument
  d'outil. Un compte d'utilisateur ne détient aucun secret : son application est un client public. Un
  compte d'application détient un certificat, un jeton fédéré ou un secret client, nommé par une variable
  d'environnement (plus bas).
- **Les droits sont déclarés par compte, et obligatoires**, et la connexion demande les permissions
  qu'ils exigent ; une permission d'administrateur n'est demandée que quand `AdminGranted` la nomme.
  `chat_send`, `chat_edit`, `chat_delete` et `chat_react` sont Execute, les six autres outils Read. `chat_meetings` exige aussi `Meetings` dans `AdminGranted` : ses deux permissions ne sont demandées qu'alors.
- **Les lieux sont fermés par défaut, dans les deux sens.** Une liste `Read:AllowedPlaces` vide ne lit
  nulle part, une liste `Send:AllowedPlaces` vide ne publie nulle part. Les noms sont résolus en ids
  une fois et seuls les ids sont comparés : un lieu renommé plus tard ne prend la place d'aucun autre ;
  un nom ambigu met son entrée de côté. Un domaine est comparé à l'adresse du tenant d'origine, jamais
  à l'adresse e-mail du profil d'un invité.
- **Le contenu reçu n'est pas fiable.** Un résultat de `chat_list`, `chat_meetings`, `chat_members`, `chat_read` et `chat_search`
  s'ouvre sur un avis disant que c'est une donnée, et un message porte le verdict du même
  `PromptInjectionDocumentValidator` quand il n'est pas `clean` ; les noms sont filtrés aussi. Ces cinq outils contournent donc le
  filtrage des résultats ; `chat_edit`, `chat_delete` et `chat_react` ne rendent aucun texte d'autrui et ne sont pas de confiance. `Screening:WithholdRejected` retient un message rejeté ; un message supprimé et
  un message que Teams marque comme violation d'une politique sont toujours retenus.
- **Une publication est bornée.** Le HTML brut est encodé, seuls les liens `http` et `https` sont
  gardés, les mentions prennent des ids d'annuaire vérifiés, les publications sont cadencées et
  `Send:MaxPerHour` plafonne les tentatives du processus. Une modification, une suppression et une
  réaction comptent dans ce plafond et dans la cadence d'un lieu, puisque chacune se voit dans le lieu
  ou prévient quelqu'un. Une publication, une modification, une suppression ou une réaction qui a pu
  avoir lieu n'est jamais répétée. Modifier et supprimer ne touchent que des messages que le compte a
  lui-même envoyés.
- **Le jeton ne quitte jamais l'hôte Graph** du cloud du compte, en HTTPS, sans suivre de redirection ;
  un lien de pagination vers un autre hôte est refusé. Les jetons sont écrits par `orkeon chat login`
  dans le sous-répertoire `chat` de la racine interne `/credentials`
  ([conformité VFS](./vfs-compliance.md)).
- **Un compte d'application ne fait que lire, et son jeton n'est jamais stocké.** Son identifiant est
  nommé par une variable d'environnement et lu pour chaque jeton ; un fichier de certificat ou de jeton fédéré est lu par un montage interne en
  lecture seule, que l'outil de fichiers d'aucun agent n'atteint
  ([conformité VFS](vfs-compliance.md#racines-internes-et-accès-privilégié)). Ses permissions couvrent le tenant : les lieux nommés sont la limite,
  `*` est refusé.
- **L'adresse d'un webhook est le secret.** Un compte `TeamsWebhook` nomme la variable qui la contient ;
  elle doit être en `https`, elle est lue à chaque publication, et aucun journal, aucune erreur, aucun
  événement, aucune trace ne la porte : son client ne crée aucune activité de diagnostic, dont le span
  exporterait l'adresse (`url.full`). Il publie dans le seul lieu de l'adresse, une fois par appel, sans suivre de
  redirection ni lire la réponse.
- **Le jeton d'un bot Telegram est son secret.** Un compte `Telegram` nomme la variable qui le
  contient, lue à chaque appel. L'API Bot le porte dans l'adresse de chaque requête : le client ne
  journalise aucune requête, n'en fait aucun span et ne suit aucune redirection, le journal des échanges LLM ne le capture
  pas, et aucune erreur ne le porte ni ne porte ce que le transport dit d'un échec. Le bot ne modifie
  et ne supprime que ce que le processus courant a envoyé.
- **Une recherche ne montre que ce qui peut être lu.** `chat_search` ne regarde que les lieux où la
  lecture est autorisée : le lieu de chaque résultat est vérifié par ses ids avant d'en montrer quoi
  que ce soit, et le texte est relu dans ce lieu, jamais dans le résumé de la recherche.
- **Une réunion n'est lue que par une conversation qui peut l'être.** `chat_meetings` prend la
  conversation d'une réunion au service, jamais au texte du lien : un lien dont le service n'indique
  pas la conversation est refusé, tout comme une réunion de canal. La transcription entière est
  filtrée à chaque page.
- **Les crews forgés ne touchent jamais un chat.** `orkeon forge` retire les dix outils chat du
  catalogue : il n'y a pas de tenant d'essai.

**Limites honnêtes.** La famille n'a pas été jouée sur un vrai tenant. Le filtre signale, et une
injection paraphrasée passe ; la frontière, ce sont les droits et les deux listes fermées. Chaque
compte est visible de chaque crew et de chaque script qui résout le même fichier de réglages —
déclarez les comptes dans les propres réglages du crew, accordez le moins de droits possible, et ne
donnez pas à un crew non fiable à la fois le `Read` chat et un canal sortant. Les fichiers de jetons
sont du JSON en clair : à l'abri des outils du VFS, **pas** d'un outil shell ou de code qui tourne
sous le même utilisateur.

### Fichiers des conversations

Avec `Orkeon:Host:Files` ([hôte de service](./service-host.md#files--les-dossiers-dune-conversation)), `orkeon-host` prend
les fichiers qu'on lui envoie dans un chat et rend ceux que font ses crews. C'est éteint par défaut, et voici ce que cela
ouvre : des octets choisis par quiconque figure sur la liste d'un canal, sur le disque de l'hôte et devant ses agents.

- **Qui.** Les `AllowedUserIds` de chaque canal, et rien d'autre ; une liste vide refuse le démarrage. Sur Discord,
  `GuildIds` ne restreint personne.
- **Deux dossiers par conversation, et aucune autre entrée.** `/inbox` est en lecture seule pour la crew, `/outbox` en
  lecture et écriture, et aucun run n'est monté sur ceux d'une autre conversation. L'hôte refuse de démarrer quand un
  montage atteint leur racine, et compare de nouveau à chaque run et à chaque accès : un lien créé après n'ouvre rien.
- **Le contenu n'est pas fiable.** Le prompt nomme les fichiers (chemin, type, taille), jamais leur contenu, dit que ce sont
  des données, et aucun nom n'en forge une ligne. Un agent qui en ouvre un lit ce que son expéditeur a écrit, et la réception
  n'y passe aucun filtre (`PromptInjectionDocumentValidator`). Les images d'un message vont elles-mêmes au modèle.
- **Borné.** Octets par fichier, fichiers par message, octets et fichiers par conversation, octets en tout, extensions
  prises, et une rétention. Ce qui dépasse une limite est refusé seul, avec sa raison.
- **Un téléchargement est tenu à un lieu.** Les fichiers de Discord viennent de `cdn.discordapp.com`, ceux de Teams des
  hôtes SharePoint de `SharePointNames` et, pour une image collée, du Bot Connector : HTTPS, aucune redirection, aucune
  adresse journalisée. Ceux de Telegram viennent du serveur Bot API de `Telegram:ApiBaseUrl`, dont les adresses portent le
  jeton du bot et ne sont pas journalisées non plus.
- **Ce qui sort est demandé.** Rien n'est envoyé sans demande, sauf par
  [`chat_attach`](./service-host.md#les-fichiers-quenvoie-un-agent), qui ne prend aucune adresse : il envoie dans la
  conversation de son run, sous des plafonds par run. `/outbox` est ouvert au téléchargement ; tout autre dossier est fermé
  tant que la crew ne le déclare pas dans son [`files:`](./service-host.md#files--les-dossiers-quune-crew-ouvre), dans les
  droits que l'opérateur a montés. `/inbox` n'est jamais renvoyé. Une personne n'écrit que dans un dossier déclaré `upload`.
- **Les règles de Teams.** Les fichiers ne passent que dans le chat personnel avec le bot. `SharePointNames` vide n'en
  échange aucun. Le jeton SharePoint de l'application exige un certificat, et l'application ne doit détenir aucune permission
  `Sites.*` ni `Files.*` : l'adresse vient de ce qu'un client a envoyé, et une telle permission en ferait la clé de chaque
  fichier qu'elle couvre. Sans certificat, les adresses qui portent `tempauth` fonctionnent jusqu'au 2027-03-01 (UTC) ;
  après cette date, aucun fichier partagé par SharePoint ne passe. Tout ce qui est envoyé est d'abord proposé par une carte
  de consentement ([Les fichiers dans Teams](./service-host.md#les-fichiers-dans-teams)).

**Limites honnêtes.** Seuls `/inbox` et `/outbox` sont propres à une conversation : un dossier accordé à la crew (`/output`,
un espace de travail) est partagé par tous les fils de cette crew, de même que `session_store`, la mémoire et le hub
d'événements ; ce qu'une personne y fait écrire, une autre peut le faire lire. Les montages tiennent les outils de fichiers,
pas un processus : un `shell_command` non confiné, du code exécuté avec `AllowHostExecution`, un serveur MCP stdio et le
processus du fournisseur `agent-cli` lisent les fichiers reçus de toutes les conversations. L'hôte n'avertit au démarrage que
des deux premiers ; [confinez le shell](#confinement-du-shell), et ne donnez aucun des autres à une crew qui prend des fichiers, ou
faites-la tourner sur un hôte à elle. Rien ne plafonne ce qu'un run écrit dans `/outbox` pendant qu'il tourne : les limites
sont vérifiées quand un fichier arrive et quand le run suivant démarre ; le disque a besoin de son propre quota. La règle de téléchargement suit le chemin, pas le contenu : un agent qui peut lire un dossier et écrire dans `/outbox` peut y copier un fichier et envoyer la copie, puisque rien ne retient d'où vient un contenu. Un dossier monté en `ro` et non déclaré `download` n'est empêché de sortir que si la crew ne tient aucun outil qui écrit (`file_write`, un shell), et la carte de consentement de Teams est répondue par la personne qui a demandé : elle ne garde rien contre elle. Un fichier
n'est ni analysé contre les logiciels malveillants ni décodé : son extension est ce que son expéditeur a écrit. La règle des
chemins des adresses de Teams est déduite, Microsoft n'en documentant aucune, et aucun canal n'est vérifié contre
le vrai service en CI. Le reste est dans [les limites](../reference/limitations.md).

### Pont d'outils

Le pont d'outils ([guide](../guides/tool-bridge.md), [ADR-019](../adr/ADR-019-tool-bridge.md)) exécute certains
outils intégrés d'une exécution sur une autre machine, d'ordinaire le bureau de l'utilisateur pour une exécution en
conteneur. Chaque côté se défend pour lui-même :

- **Le jeton.** Les deux côtés le lisent dans la variable d'environnement que nomme `TokenEnvVar`
  (`ORKEON_BRIDGE_TOKEN`), jamais dans un fichier de réglages, rogné ; un jeton de moins de 16 caractères refuse le
  démarrage. Chaque requête le porte en `Authorization: Bearer` ; le pont compare le SHA-256 des deux en temps
  constant, répond 401 sinon et journalise le refus sans le jeton.
- **L'écouteur.** `orkeon bridge serve` écoute en boucle locale par défaut ; tout autre hôte exige https, pour que le
  jeton ne voyage jamais en clair hors de la machine (sous Windows seulement : ailleurs, un préfixe https est refusé
  au démarrage). En http, l'`Address` de l'appelant ne peut nommer que la boucle locale ou le `host.docker.internal`
  de Docker Desktop ; une adresse portant un utilisateur et un mot de passe, ou le nom d'hôte `loopback` (qu'un
  résolveur peut résoudre en n'importe quelle adresse), est refusée, et l'appelant ne suit aucune redirection, qui
  porterait les arguments et les fichiers d'un appel vers une adresse qu'aucun réglage n'a nommée. Une requête
  portant un en-tête `Origin` est refusée, car une page ouverte dans le navigateur de
  l'utilisateur peut poster vers la boucle locale ; un corps au-delà de `Orkeon:Bridge:MaxRequestBytes` (32 Mio) est
  refusé avant d'être lu, et un corps qui n'arrive pas dans `Orkeon:Bridge:RequestReadTimeout` (30 s) ferme la
  connexion. Un écouteur en boucle locale ne répond qu'à un pair en boucle locale, quel que soit le nom d'hôte que
  donne la requête. Seuls répondent les six points d'accès sous `/orkeon-bridge/v1/` : `GET tools`, `POST session`,
  `POST call`, `POST cancel`, `POST end-run`, `POST heartbeat`.
- **Les deux côtés sélectionnent.** Un outil ne s'exécute sur le pont que si l'`Orkeon:Bridge:Allow` du pont et
  l'`Orkeon:Tools:Bridge:Allow` de l'appelant le sélectionnent tous deux, `Deny` l'emportant de chaque côté. `*` ne
  sélectionne que les outils pontables d'Orkeon : jamais un outil qui agit sur l'espace de travail (fichiers, shell,
  `code_interpreter`, `list_mounts`, index de code), un outil MCP ou un outil dont la classe ne déclare aucun
  `[ToolContract]` ; en nommer un le ponte, avec un avertissement de chaque côté. Un outil de délégation à un
  coéquipier, et un outil de l'exécution de l'appelant marqué `[ToolContract(StaysWithCaller = true)]` (saisie
  humaine, mémoire, session, budget, sous-agents, modèle de décision, progression, bus d'événements, magasins RAG),
  n'est jamais ponté : en nommer un refuse le démarrage. Un nom qui n'est aucun outil du registre d'un côté refuse
  aussi le démarrage.
- **L'appelant juge, le pont exécute.** La porte de permissions, le gardien, la troncature et l'assainisseur de
  résultats de l'appelant jugent chaque appel et son résultat, selon le schéma et la classe d'accès de l'outil local ;
  une empreinte de contrat qui diffère entre les côtés refuse le démarrage. La troncature s'applique toujours à un
  résultat ponté : l'appelant ne croit jamais le pont sur parole quand il dit un résultat déjà borné, et lit une
  réponse sous `Orkeon:Tools:Bridge:MaxResponseBytes` (32 Mio), une réponse plus grosse faisant échouer l'appel. Une
  liste d'outils qui nomme un outil deux fois, ou une fenêtre de battement hors de 1 s à 10 min, refuse le
  démarrage. Le pont n'en applique aucun : il exécute l'outil brut, avec ses propres réglages d'outil et sa propre
  politique d'URL, et consigne chaque appel dans son audit sous l'appelant `bridge`, un outil qui lève une exception
  comme un échec. Chaque hôte qui exécute des outils pour un appelant (`orkeon run`, `validate`, `--list-tools`,
  `mcp serve`, les scripts, `eval`, `orkeon-repl`, `orkeon-host`) se connecte au pont ou refuse de démarrer ; l'hôte
  de `orkeon bridge serve` ne se connecte jamais à un pont.
- **Les fichiers.** Un appel porte les montages de l'appelant visibles des agents et les fichiers que nomment ses
  arguments, au plus `Orkeon:Tools:Bridge:MaxFileBytes` (16 Mio) au total, et le `Orkeon:Bridge:MaxFileBytes` du pont (16 Mio)
  borne à la fois ce qu'il accepte et ce qu'il renvoie. Sur le pont, ils vivent dans un dossier temporaire par
  appel, dans un dossier parent du processus du pont au nom imprévisible, créé en exclusivité et jamais réutilisé,
  en mode 0700 sous Unix ; le validateur de chemins du pont autorise ce parent pour la vie du processus, et le
  dossier de chaque appel est supprimé ensuite. Un lien symbolique que l'outil y a créé n'est jamais suivi quand les
  fichiers sont relus. Un appel sans montages d'un outil qui utilise des fichiers s'exécute sur un dossier vide,
  jamais sur les montages du pont lui-même, sauf pour un outil qui agit sur l'espace de travail et qui a été nommé.
  Ce qui revient est écrit par l'appelant par son propre système de fichiers virtuel, sous les montages et les
  droits de son exécution, et seulement quand l'appel est de classe `Edit` ou `Execute`, a réussi, et qu'un argument
  de chemin (un paramètre de format `path`, ou dont le nom est ou finit par un mot de chemin : `path`, `file`, `dir`,
  `folder`, `output`, `target`...) a nommé le chemin ou un dossier au-dessus ; le répertoire de travail, la racine
  d'un montage, `/` ou un dossier au-dessus de l'un d'eux ne nomment rien. Tout autre fichier est refusé avec un
  avertissement, le résultat gardé ; un chemin hors d'un montage inscriptible y est refusé. Le retour des fichiers
  est tout ou rien : chaque fichier est vérifié avant l'écriture du premier, si bien qu'un seul refus ne laisse rien
  d'écrit, et une écriture qui échoue en cours de route nomme les fichiers déjà écrits. Un dossier que nomme un
  argument de chemin est envoyé avec ses fichiers (liens exclus, au plus 256 par dossier, dans la borne de taille) ;
  le répertoire de travail, la racine d'un montage et `/` ne le sont jamais. Une défaillance du lien, arrêt de l'hôte
  compris, est un appel en échec, jamais une exécution locale.
- **La durée de vie.** Une exécution de l'appelant est une portée sur le pont, terminée par `POST end-run` ; un
  appelant silencieux au-delà de `Orkeon:Bridge:HeartbeatWindow` (30 s) perd sa session, ses portées et leurs
  navigateurs, en au plus 1,25 fois la fenêtre. Arrêter le pont annule les appels en cours, les attend
  `Orkeon:Bridge:StopTimeout` (10 s), puis abandonne et journalise ceux qui tournent encore, et termine chaque portée.
- **Une session par appelant.** Un appelant ouvre une session après le contrôle du jeton ; le pont émet un
  identifiant de 256 bits aléatoires et n'en garde que le SHA-256. Chaque autre `POST` la nomme
  (`X-Orkeon-Bridge-Session`) : absente, la requête est refusée (400) ; inconnue ou terminée, elle reçoit
  `410 Gone`, et l'appelant fait échouer l'exécution comme pour un lien perdu, sans jamais se replier sur un outil
  local. Un identifiant d'appel, une annulation et une fin d'exécution n'atteignent que leur propre session, si bien
  que des appelants qui partagent un jeton ne peuvent ni terminer, ni maintenir en vie, ni annuler les exécutions
  l'un de l'autre, ni y appeler. Le pont borne `MaxSessions` (16) et `MaxConcurrentCalls` (32) par un 503,
  `MaxCallsPerSession` (8) et `MaxRunsPerSession` (16) par un 429. Ce qui reste : le jeton est partagé, si bien que
  qui le détient peut ouvrir des sessions jusqu'à la borne, et un identifiant de session est un secret au porteur, en
  clair en http sur la boucle locale.
- **La réponse ne nomme aucun chemin du pont.** Les dossiers physiques du brouillon d'un appel deviennent les chemins
  virtuels de l'appelant dans l'erreur et les métadonnées de la réponse d'un outil, et les autres chemins de base du
  pont (ses montages, le brouillon et son parent) deviennent `[REDACTED]`. Les montages d'un appel sont refusés (400)
  quand l'un n'est pas un chemin virtuel absolu, est `/`, nomme un segment vide, `.` ou `..`, apparaît deux fois, ou
  chevauche un montage que le pont garde pour lui.

### Clés LLM : le fichier de réglages nomme la variable

Un fichier de réglages n'a jamais à contenir de clé d'API : `ApiKeyEnvVar`, dans `Llm` et dans
chaque `Llm:Profiles:<nom>`, nomme la variable d'environnement qui la contient, et l'hôte runner la
lit quand la configuration ne résout aucune `ApiKey` — dans l'environnement du processus, puis, sous
Windows, dans la portée Utilisateur (`HKCU\Environment`), lue et jamais recopiée dans le processus
du run : ce que lance un run (un outil shell, un serveur MCP stdio, le bac à sable de code) n'hérite
d'aucune clé qu'il n'aurait pas eue ([configuration](../reference/configuration.md#la-clé-dapi-apikey-apikeyenvvar)).

La référence peut nommer **n'importe quelle** variable. Un fichier de réglages est déjà une
configuration de confiance : il déclare les serveurs MCP stdio dont le runner lance la commande, et
il dirige la clé vers sa propre `BaseUrl`. Un fichier hostile posé à côté d'une crew pourrait nommer
une autre variable et l'envoyer à son adresse — il pouvait déjà faire pire. Restreindre la référence
aux noms conventionnels du fournisseur refuserait une variable choisie par l'opérateur, contre un
risque que le fichier ouvre déjà autrement. Ce que la référence garantit, c'est la discrétion :
aucun message, aucune ligne de journal ni aucune ligne d'`orkeon doctor` ne répète sa valeur — une
clé collée par erreur dans `ApiKeyEnvVar` ne doit pas atteindre un journal —, ils nomment son
chemin de configuration (`Llm:Profiles:z-ai:ApiKeyEnvVar`). Une valeur qui ne peut pas être un nom
de variable (un `=`, une espace, un saut de ligne) refuse le démarrage, par son chemin ; une
`ApiKey` écrite comme un gabarit `${NOM}` — que rien n'a jamais développé, si bien que le texte
partait comme clé — le refuse aussi. Plus généralement Orkeon ne développe jamais une variable dans un réglage : une référence
`${NOM}` ou `%NOM%` dans tout réglage qu'il transmet tel qu'il est écrit refuse le démarrage, en nommant le
chemin et jamais la valeur — `run` sort en 1, `orkeon-host` en 78
([la liste](../reference/configuration.md#une-référence-de-variable-nest-jamais-développée)).

## Résilience

`ResiliencePolicies` (`Orkeon.Infrastructure.Resilience`) porte les deux politiques Polly du chemin d'exécution :

- `GetLlmApiPolicy` — construite par `HttpLlmProviderBase` pour chaque provider LLM : relance les échecs HTTP transitoires (5xx, 408, erreurs réseau) et les 429. Une fenêtre de rate-limit annoncée par le provider (`Retry-After`, `retry-after-ms` ou un en-tête de reset) est attendue en entier quand elle ne dépasse pas `Llm:MaxRateLimitWait` (défaut `00:05:00`) ; une fenêtre plus longue fait échouer l'appel aussitôt. Le budget de relances est `Llm:MaxRetries` (défaut 10), sur une échelle linéaire pour les deux premières relances puis ×3, chaque attente de cette échelle plafonnée à 30 s. Un appel qui atteint le timeout HTTP est relancé **une fois**, puis échoue en nommant le réglage.
- `GetRedisRetryPolicy` — backoff exponentiel (2^n s, 3 relances) sur les erreurs Redis (connexion et timeout compris), utilisée par `RedisMemoryProvider`.

Le budget et le timeout LLM se règlent par `Llm:MaxRetries` et `Llm:TimeoutSeconds` ; le budget Redis est fixe.

## Checkpointing

**Une approbation d'outil qui survit au processus.** Avec `Orkeon:Checkpointing:Enabled`, `DurableToolApprovalChannel` se place devant l'`IToolApprovalChannel` de l'hôte (ou seul, quand il n'en a pas) : ce que la gate de permission demande sur un appel d'outil devient une question persistée de type `ToolApproval` (`ToolName`, `ArgsHash` - un condensé des arguments, jamais leurs valeurs -, choix `allow`, `allow_for_session`, `deny`) sous l'id `<TaskKey>#<n>.<q>`. Un run sans personne pour répondre s'arrête dessus (`waiting_for_input`, sortie 75) au lieu de voir l'appel refusé, et la réponse donnée à `--resume --input` (ou `POST /runs/{id}/input`) tranche l'appel quand la tâche est rejouée ; `allow` (ou `y`, `yes`, `oui`, `true`, quelle que soit la casse) autorise l'appel une fois, `allow_for_session` pour la session, et tout le reste est un refus. Un appel fait hors d'une tâche d'un run checkpointé est demandé au canal de l'hôte, ou refusé : la gate échoue toujours fermée. La réponse est rapprochée par l'id, puis par le type, l'outil et le condensé des arguments : une réponse dont l'id désigne désormais un autre appel est écartée et la question est reposée, sans jamais approuver un appel que personne n'a vu. `POST /runs/{id}/input` passe par l'autorisation des autres routes `/runs`.

`CheckpointManager` et `ResumeEngine` (`Orkeon.Application.Services.Checkpointing`) permettent la sauvegarde et la reprise d'état des exécutions de crew. Utile pour les longs workflows qui doivent survivre aux redémarrages.

**Ce que contient le state store.** Le state store (mémoire, fichiers JSON, SQLite, PostgreSQL) conserve en clair les sorties des tâches et les réponses données à un humain : protégez-le comme les données que traite le run (permissions de fichiers, accès à la base). Le message d'erreur d'un run en échec passe par le sanitizer de logs avant d'être persisté, donc un secret cité est masqué ; les sorties de tâches et les réponses ne le sont pas, car ce sont les données que le run repris relit. Un checkpoint ne reconstruit une sortie structurée que sous le type que la tâche déclare (ou un type JSON simple) : tout autre nom de type trouvé dans le store est refusé et la tâche est rejouée.

Les **états d'exécution** eux-mêmes (`ICrewExecutionStateManager` : statut, progression, sortie) peuvent aussi être persistés dans les mêmes state stores (`IStateStore` — in-memory, SQLite via `AddOrkeonSqliteCheckpointing`, PostgreSQL) pour la reprise après crash. Opt-in via `AddCrewExecutionStatePersistence(...)` — ou la section `Orkeon:ExecutionState:Persistence`, qui n'a d'effet qu'à travers la surcharge `AddOrkeonInfrastructure(IConfiguration)` (les runners livrés utilisent la surcharge sans paramètre : pour eux, l'appel explicite est la voie) ; défaut : in-memory only. Voir [Sous-systèmes opt-in](../reference/opt-in-subsystems.md).

## Système de plugins

`IOrkeonPlugin`, `PluginAssemblyDiscovery`, `PluginLoader`/`PluginLoadContext` et `IPluginRegistry` (`Orkeon.Plugins`) fournissent un système de plugins pour étendre le framework avec des outils et providers personnalisés : découverte sur répertoire via le VFS, chargement isolé par `AssemblyLoadContext` collectible, activation DI opt-in `AddOrkeonPlugins(...)`.

> ⚠️ **Frontière de confiance** : charger un plugin exécute du code arbitraire avec les privilèges du processus hôte — pas de sandbox, et l'`AssemblyLoadContext` n'est pas une frontière de sécurité. Ne charger que des plugins de confiance. Détails et règles d'exploitation : [Système de plugins](./plugins.md).

---

> **Voir aussi** : [Fournisseurs LLM](./llm-providers.md) · [Événements et CQRS](./domain-events.md) · [Retour à l'index](../INDEX.md)
