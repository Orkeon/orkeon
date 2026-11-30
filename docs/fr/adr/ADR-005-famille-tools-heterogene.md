> 🇬🇧 [English version](../../adr/ADR-005-famille-tools-heterogene.md)

> **Voir aussi** : [ADR-003 — Shared kernels secondaires](./ADR-003-shared-kernels-secondaires.md) · [Retour à l'index](../INDEX.md)

# ADR-005 — Famille `Tools.*` hétérogène : `Tools.Web` et `Tools.EventHub` dépendent de `Application`

**Statut** : Accepté · **Date** : 2026-06 · **Portée** : `Orkeon.Tools.Web` → `Orkeon.Application` ; `Orkeon.Tools.EventHub` → `Orkeon.Application`

## Contexte

La famille de paquets d'outils `Tools.*` n'est pas homogène dans ses dépendances :

- **Quatre paquets** (`Tools.Code`, `Tools.Data`, `Tools.FileSystem`, `Tools.Analysis`) se contentent
  de `Orkeon.Tools.Abstractions` (+ abstractions), conformément au profil attendu : un outil ne
  devrait dépendre que des contrats d'outils et du `Domain`.
- **Deux paquets** (`Tools.Web` et `Tools.EventHub`) montent jusqu'à `Orkeon.Application`.

Cette asymétrie peut surprendre un contributeur qui s'attend à ce que tous les paquets `Tools.*`
partagent le même socle de dépendances.

## Décision

**Accepter et documenter** que `Tools.Web` et `Tools.EventHub` dépendent de `Application`, parce que
leurs outils ont besoin de services applicatifs (ports/use cases) que `Tools.Abstractions` seul
n'expose pas — par exemple la coordination de tâches, les canaux A2A, ou des services de
contexte applicatif.

Le sens de dépendance reste correct : `Tools.Web`/`Tools.EventHub` sont des paquets périphériques qui
dépendent de `Application` (couche interne), et non l'inverse. Aucun cycle, aucune inversion.

## Alternatives rejetées

1. **Forcer tous les `Tools.*` à ne dépendre que de `Tools.Abstractions`.** Rejeté : cela exigerait
   de dupliquer ou de remonter dans `Tools.Abstractions` des contrats applicatifs qui n'ont pas leur
   place dans un paquet d'abstractions d'outils pures, ou d'introduire des indirections artificielles.
2. **Déplacer `Tools.Web`/`Tools.EventHub` hors de la famille `Tools.*`.** Rejeté : ce sont bien des
   fournisseurs d'outils ; leur place dans la nomenclature `Tools.*` est cohérente côté découverte et
   packaging.

## Conséquences

- **Positif** : la règle implicite « un paquet `Tools.*` peut dépendre de `Application` quand ses
  outils requièrent des services applicatifs » est désormais explicite. Les revues n'ont plus à
  trancher ce cas au coup par coup.
- **Vigilance** : préférer dépendre de `Tools.Abstractions` seul tant qu'un outil n'a pas de besoin
  applicatif avéré ; ne remonter vers `Application` que sur nécessité documentée.

## Amendement (2026-08-23)

La répartition des packages du Contexte a dérivé — exactement la dérive que la
clause de Vigilance existe pour consigner. État courant : seul `Tools.Code` colle
encore au profil « abstractions seulement » parmi les quatre listés à l'origine.
`Tools.Data`, `Tools.FileSystem` et `Tools.Rag` référencent désormais le concret
`Orkeon.Rag` (pour les outils de recherche adossés au RAG), qui référence lui-même
`Orkeon.Application` (amendement ADR-006 du 2026-07-25) — ils atteignent donc
`Application` transitivement ; `Tools.Analysis` référence le concret
`Orkeon.Analysis`. La décision elle-même est inchangée : monter est légitime quand
c'est documenté, et l'ADR-006 documente les couplages RAG.

Depuis (2026-09-26) : `Tools.Web` référence le concret `Orkeon.Rag` en plus
d'`Application` ; `Tools.Email` ([ADR-012](./ADR-012-email-tool-family.md)) atteint
`Application` par la même voie transitive, via `Orkeon.Rag` et son détecteur
d'injection de prompt ; `Tools.Embeddings.Local` colle au profil « abstractions
seulement » (`Domain`, `Tools.Abstractions`, `Analysis.Abstractions`).

## Amendement (2026-10-29)

`Tools.Drive` ([ADR-013](./ADR-013-drive-tool-family.md)) référence `Domain`, `Tools.Abstractions`, `Orkeon.Constants.Configuration` et le `Orkeon.Rag` concret ; il atteint donc `Application` de façon transitive via `Orkeon.Rag`, comme `Tools.Web` et `Tools.Email`.

## Amendement (2026-11-06)

`Tools.Web` référence aussi le `Orkeon.Analysis` concret : l'outil `browser` (nommé `firefox` quand ceci fut décidé) lit une page comme un graphe sémantique, dans un `InMemoryRaggableStore` à lui par page (jamais l'index de code de l'hôte), et la projection du plan d'une page vit dans `Orkeon.Analysis` (`PageOutlineMapper`), à côté des autres mappers, parce que les mutateurs d'un nœud du graphe lui sont internes. `Orkeon.Analysis` fait déjà partie du paquet `Orkeon` : la fermeture des paquets est inchangée.

## Amendement (2026-11-23)

`Tools.Chat` ([ADR-021](./ADR-021-chat-tool-family.md)) référence `Domain`, `Tools.Abstractions`, `Orkeon.Constants.Configuration` et le `Orkeon.Rag` concret (le détecteur d'injection de prompt) ; il atteint donc `Application` de façon transitive via `Orkeon.Rag`, comme `Tools.Drive`.
