# Tour des fonctionnalités

Le **Photo Stand** automatise l'ensemble du flux d'un stand photo événementiel : de la capture sur l'appareil jusqu'à la remise du tirage papier au participant, avec suivi en direct sur plusieurs écrans ou tablettes.

---

## Vue d'ensemble du parcours photo

```mermaid
flowchart LR
    Cam["Appareil photo\n(tethering / dossier watch)"]
    Ingest["IngestSvc\nWatermark + Miniature"]
    S3["Stockage S3\n(full/ & low/)"]
    UI["Kiosque Frontend\n(PC / Tablettes)"]
    Job["JobSvc\nAPI + PostgreSQL + Watchdog"]
    MQ["RabbitMQ\nprint.jobs / print.status"]
    Print["PrintSvc\nSpooler Imprimante"]

    Cam --> Ingest --> S3
    S3 -->|"Miniatures low/"| UI
    UI -->|"Ticket (#N)"| Job --> MQ --> Print
    S3 -->|"HD full/"| Print
    Print -->|"Statut temps réel"| MQ --> Job -->|"SSE"| UI
```

---

## 1. Ingestion automatique des photos (`IngestSvc`)

Dès qu'un fichier `.jpg` ou `.jpeg` apparaît dans le dossier surveillé (`infra/volumes/capture/<STAND_ID>/watch/`), `IngestSvc` le traite automatiquement en arrière-plan :

- **Détection temps réel & reprise au démarrage** : surveillance via `FileSystemWatcher` (créations et renommages atomiques) + scan complet du dossier `watch/` au lancement et toutes les `SweepIntervalMs` ms (1 500 ms par défaut, utile sous Docker Desktop Windows/macOS sans `inotify`).
- **Validation stricte** : attente de fin d'écriture (fichier non verrouillé et non vide), vérification des *magic bytes* JPEG (`FF D8 FF`) et de la taille maximale (50 Mo par défaut) ; les fichiers corrompus ou invalides sont isolés dans `failed/`.
- **Auto-orientation EXIF** : redressement automatique des photos prises en portrait/paysage.
- **Double Watermark HD** : incrustation de 2 logos PNG (ex. bas-gauche `IONIS.png`, bas-droite `Ephemere_Logo_Blanc.png`) mis en cache en mémoire, dimensionnés de façon relative comme le logiciel [watermarker](https://github.com/Association-Ephemere/watermarker) (`ScaleRatio` 0.09, `MarginRatioX/Y` 0.02, référence `√(largeur × hauteur)` de la photo ; mode pixels hérité avec `ScaleRatio=0` + `PaddingX/Y`, `HeightPx`) ; encodage JPEG HD qualité `92`.
- **Génération de miniature** : création d'une version légère (`800×800` max, qualité `82`) stockée sous `low/` pour un chargement fluide de la galerie sur tablette Wi-Fi.
- **Nommage unique multi-stands** : format `{StandId}_{TimestampUTC}_{Guid}.jpg` permettant à plusieurs stands photo d'alimenter simultanément le même bucket S3 sans collision.
- **Upload résilient & archivage local sûr** : upload `full/` puis `low/` avec retries exponentiels, rollback de `full/` si `low/` échoue, cache d'empreinte anti-doublon et déplacement sans écrasement vers `processed/`.

---

## 2. Interface kiosque opérateur (`frontend`)

Accessible depuis un navigateur sur le PC du stand ou des tablettes sur le réseau local (via Caddy sur le port `80`).

### 2.1. Galerie photo (`/`)
- **Scroll infini** : chargement par lots de 20 photos (`GET /photos`) déclenché automatiquement par `IntersectionObserver` avec lazy-loading natif des images.
- **Rafraîchissement automatique** : détection périodique des nouvelles prises de vue (intervalle configurable au runtime via `VITE_PHOTO_REFRESH_INTERVAL`, 10 s par défaut) qui s'ajoutent en haut de la grille.
- **Modale plein écran** : clic sur une photo ou une miniature du ticket pour afficher en grand, navigation clavier (`←`, `→`, `Échap`) et boutons `+`/`-`. L'indexation par clé photo empêche la modale de sauter lorsque de nouvelles photos arrivent en arrière-plan.
- **Sélection rapide** : boutons `+`/`-` et badge numérique directement sur chaque carte photo.

### 2.2. Ticket d'impression & carnet de tickets (barre latérale)
- **Panier persistant** : la sélection en cours est sauvegardée dans `localStorage` et résiste à un rechargement de page.
- **Résumé temps réel** : affiche le numéro de ticket courant (`Ticket #N`), le nombre de photos distinctes et le total de tirages.
- **Gestion du carnet** : le numéro de ticket s'incrémente automatiquement après chaque envoi. Lorsque le dernier ticket du carnet (`Ticket Max`) est atteint, une notification prévient l'opérateur et le redirige automatiquement vers `/parameters` pour configurer le carnet suivant.
- **Envoi & annulation** : bouton `Imprimer #N` (convertit automatiquement les clés `low/` en clés `full/` pour l'impression HD) et `Annuler le ticket`.

### 2.3. Suivi des impressions en temps réel (`/jobs`)
- **Priorisation intelligente** : les jobs non archivés sont triés côté serveur par priorité opérationnelle (`Impression → En attente → En file → Erreur → Terminé`), puis par date décroissante.
- **Temps réel via SSE** : chaque job actif (`queued`, `requeued`, `printing`) ouvre un flux Server-Sent Events (`GET /jobs/{id}/stream`) avec reconnexion exponentielle automatique en cas de coupure Wi-Fi, mettant à jour la barre de progression (`printed / total`) sans recharger la page.
- **Aperçu léger & détails** : affiche les miniatures `low/` (avec repli automatique sur `full/` si besoin), le nombre de copies par photo, le total de tirages et un clic vers la modale HD.
- **Diagnostic d'erreur visible** : en cas d'échec (papier épuisé, photo introuvable, imprimante hors ligne), le motif exact renvoyé par `PrintSvc` s'affiche directement sous la ligne du job.
- **Actions opérateur** :
  - **Relancer** : recrée immédiatement un nouveau job d'impression avec les mêmes photos et le même numéro de ticket.
  - **Archiver** : marque le ticket comme remis au participant (`archived`) et le retire de la file active.

### 2.4. Paramètres (`/parameters`)
- Permet de définir à tout moment le **Numéro de ticket actuel** et le **Ticket Max** du carnet (défaut `1` à `100`), avec validation (`>= 1` et `actuel <= max`) et persistance immédiate.

### 2.5. Résilience côté navigateur
- **`ErrorBoundary`** : capture toute erreur de rendu imprévue avec écran de récupération en français (recharger / retour galerie).
- **Retries HTTP automatiques** : les requêtes `GET` idempotentes bénéficient d'un backoff exponentiel sur erreur réseau ou 5xx (jamais sur `POST`/`PATCH` pour éviter les doubles impressions).

---

## 3. Orchestration, fiabilité & reprise sur panne (`JobSvc`)

- **Validation stricte des commandes** : contrôle du préfixe `full/`, de l'extension `.jpg`/`.jpeg`, anti path-traversal, nombre de copies (`1..100`) et nombre de photos (`1..200`).
- **Diffusion temps réel multi-clients** : utilise `PostgreSQL LISTEN/NOTIFY` (`job_status`) redistribué via des canaux bornés par `jobId` vers tous les navigateurs connectés, avec heartbeats `: keepalive` toutes les 15 s (évite les coupures proxy).
- **Watchdog anti-blocage (`StuckJobsWatchdog`)** : vérifie périodiquement les jobs bloqués en `queued`, `requeued` ou `printing` au-delà du seuil configuré :
  - ré-émet le job sur RabbitMQ avec `startFromIndex = printed` pour **ne pas réimprimer** les photos déjà sorties ;
  - passe le job en `error` (`max retries reached`) une fois le nombre maximal de tentatives dépassé.
- **Machine à états & Dead-Letter Queue** : ignore les messages de statut hors ordre (un job `done` ou `archived` ne peut pas régresser), achemine les messages permanents/corrompus vers `photostand.dlx` / `print.status.dlq`, et requeue proprement les erreurs DB transitoires.

---

## 4. Impression physique (`PrintSvc`)

- **Traitement unitaire sécurisé** : `prefetch = 1` sur `print.jobs` ; l'acquittement RabbitMQ (`BasicAck`) n'intervient qu'**après** traitement complet du job (sinon `BasicNack` avec `requeue` sur arrêt du service ou erreur inattendue).
- **Téléchargement S3 validé** : retries exponentiels sur erreurs réseau/S3 transitoires, échec rapide sur objet manquant ou droits invalides, vérification JPEG + taille max, fichiers temporaires isolés par `JobId` (protection anti-traversal et noms Windows réservés) et purgés au démarrage comme après chaque tirage.
- **Suivi réel du spooler Windows** : envoi via `PrintDocument` (format papier configurable, ex. 6×4 pouces, multi-copies) et attente de fin réelle via WMI `Win32_PrintJob` avec détection des bourrages, erreurs papier, annulations et timeout configurable (`JobTimeoutSeconds`).
- **Arrêt propre sur erreur partielle** : si la 2e photo d'un ticket de 3 échoue, le job s'arrête immédiatement en statut `error` avec `printed = 1`, sans écraser l'état par `done`, ce qui permet une reprise exacte à partir de la 2e photo.

---

## 5. Topologies de déploiement supportées

| Mode | Profil Docker Compose | Usage |
| --- | --- | --- |
| **Single-PC Windows** | `primary` + `PrintSvc` en service Windows natif | 1 PC Windows héberge Docker + imprimante USB |
| **Single-PC Linux** | `primary,print-vm` | 1 PC Linux héberge toute la stack + VM Windows KVM avec USB passthrough |
| **Double-PC (2 stands)** | PC A : `primary` (+ `docker-compose.double-pc.yml`)<br>PC B : `secondary` (ou `secondary,print-vm`) | 2 postes photo partageant le même stockage S3, la même galerie et la même file d'impression |
| **Outils d'admin** | Ajouter `,tools` (ex. `primary,tools`) | Active pgAdmin sur `127.0.0.1:5050` |
