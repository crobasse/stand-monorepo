# Architecture technique & Contrats

Ce document détaille l'architecture du monorepo, les échanges entre services, la segmentation réseau, les contrats partagés et les mécanismes d'observabilité.

---

## 1. Topologie des services & réseaux Docker

Les conteneurs sont isolés sur **3 réseaux Docker distincts** définis dans [`infra/docker-compose.yml`](../infra/docker-compose.yml) :

```mermaid
flowchart TB
    subgraph LAN["Réseau Local Événement (LAN)"]
        Client["Tablettes / PC Stand\n(Navigateurs)"]
    end

    subgraph edge_net["edge_net (Exposition HTTP)"]
        Caddy["Caddy (:80 → :8080)\nReverse-Proxy unique"]
        FE["frontend\nNginx non-root (:8080)"]
    end

    subgraph app_net["app_net (Services applicatifs)"]
        Job["job-svc\nASP.NET Core (:8080)"]
        Ingest["ingest-svc\n.NET 8 Worker (:8081)"]
        RMQ["RabbitMQ 4.4\n(:5672 / :15672 localhost)"]
        S3["RustFS / MinIO S3\n(:9000 / :9001 localhost)"]
        PrintVM["PrintSvc\n(Windows natif ou print-vm KVM)"]
    end

    subgraph data_net["data_net (internal: true — isolé)"]
        PG["PostgreSQL 16\n(aucun port hôte)"]
        PgAdmin["pgAdmin (:5050 localhost)\n[profil tools]"]
    end

    Client -->|"HTTP :80"| Caddy
    Caddy -->|"/"| FE
    Caddy -->|"/api/* (SSE)"| Job
    Caddy -->|"/{bucket}/* (GET/HEAD)"| S3

    Ingest -->|"Upload full/ & low/"| S3
    Job -->|"Presigned URLs"| S3
    Job -->|"print.jobs"| RMQ
    RMQ -->|"print.status"| Job
    RMQ <-->|"print.jobs / print.status"| PrintVM
    PrintVM -->|"Download full/"| S3

    Job <-->|"EF Core + LISTEN/NOTIFY"| PG
    PgAdmin -.-> PG
```

### Principes de sécurité réseau & conteneurs
- **Point d'entrée LAN unique** : seul `caddy` écoute sur le réseau local (`0.0.0.0:${HTTP_PORT:-80}`). Les photos S3 passent par Caddy en lecture seule (`GET`/`HEAD` uniquement, en préservant l'en-tête `Host` pour la signature S3 SigV4).
- **PostgreSQL 100 % isolé** : aucun port publié sur l'hôte ; réseau `data_net` marqué `internal: true`.
- **Services admin limités à `127.0.0.1`** : RabbitMQ UI (`15672`), RustFS Console (`9001`), pgAdmin (`5050`), noVNC/RDP `print-vm` (`8006`/`3389`). En mode Double-PC, [`docker-compose.double-pc.yml`](../infra/docker-compose.double-pc.yml) n'ouvre `:9000` et `:5672` que sur `LAN_BIND_IP`.
- **Durcissement des conteneurs** : utilisateurs non-root (`caddy` `65534`, `frontend` `101`, `job-svc` `app`, `ingest-svc` `PUID:PGID`), `cap_drop: [ALL]`, `no-new-privileges:true`, `read_only: true` sur `caddy` et `frontend`, limites CPU/RAM/PIDs et rotation des logs (`10m × 3`).
- **Secrets hors Git** : générés localement par [`infra/scripts/init-env.sh`](../infra/scripts/init-env.sh) en mode `0600` ; aucun mot de passe en dur dans les `appsettings.json`.

---

## 2. Cycle de vie d'un job d'impression

```mermaid
sequenceDiagram
    participant Op as Frontend (Kiosque)
    participant API as JobSvc
    participant DB as PostgreSQL
    participant MQ as RabbitMQ
    participant Prt as PrintSvc

    Op->>API: POST /jobs { photos: ["full/..."], ticketNumber }
    API->>DB: INSERT Job (status=queued) + JobPhotos (Order)
    API->>MQ: Publish PrintJobMessage (exchange: photostand, rk: print.jobs)
    API-->>Op: 201 Created { jobId, status: "queued" }

    Op->>API: GET /jobs/{jobId}/stream (SSE)
    MQ->>Prt: Deliver PrintJobMessage (prefetch=1, autoAck=false)
    Prt->>MQ: Publish PrintStatusMessage { status: "printing", printed: 0 }
    MQ->>API: Consume print.status
    API->>DB: UPDATE Job + SELECT pg_notify('job_status', payload)
    DB-->>API: NOTIFY job_status
    API-->>Op: SSE data: { status: "printing", printed: 0, total: N }

    loop Pour chaque photo à partir de startFromIndex
        Prt->>Prt: Téléchargement S3 + validation JPEG + impression + WMI wait
        Prt->>MQ: Publish { status: "printing", printed: k }
        MQ->>API: Update DB + pg_notify
        API-->>Op: SSE data: { status: "printing", printed: k, total: N }
    end

    Prt->>MQ: Publish { status: "done", printed: N, total: N }
    Prt->>MQ: BasicAck(deliveryTag)
    MQ->>API: Update DB (done) + pg_notify
    API-->>Op: SSE data: { status: "done" } (fermeture flux)
```

---

## 3. Contrats partagés (`Stand.Contracts`)

La librairie [`services/Stand.Contracts`](../services/Stand.Contracts/src/Stand.Contracts/Stand.Contracts.csproj) centralise les contrats partagés entre `JobSvc`, `PrintSvc` et `IngestSvc` :

### Topologie RabbitMQ (`MessagingConstants`)
| Constante | Valeur | Rôle |
| --- | --- | --- |
| `ExchangeName` | `photostand` | Exchange `direct` durable principal |
| `DeadLetterExchangeName` | `photostand.dlx` | Exchange `direct` durable pour les messages rejetés |
| `PrintJobsQueue` / `PrintJobsRoutingKey` | `print.jobs` | Commandes d'impression (`JobSvc → PrintSvc`) |
| `PrintStatusQueue` / `PrintStatusRoutingKey` | `print.status` | Retours d'état (`PrintSvc → JobSvc`) |
| `PrintStatusDeadLetterQueue` | `print.status.dlq` | Messages de statut invalides ou orphelins |

### Conventions S3 (`StorageConstants`)
- Bucket par défaut : `photostand`
- Photos HD watermarkées (impression) : `full/{standId}_{timestamp}_{guid}.jpg`
- Miniatures galerie & suivi jobs : `low/{standId}_{timestamp}_{guid}.jpg`
- Conversion déterministe via `StorageConstants.ToThumbnailKey()` / `StorageConstants.ToFullKey()`.

### Messages JSON (`ContractJsonOptions.Default`)

**`PrintJobMessage`** (`print.jobs`) :
```json
{
  "jobId": "12345678-1234-1234-1234-123456789abc",
  "photos": [
    { "photoStorageKey": "full/stand-a_20261128_120000_000_abc.jpg", "copies": 2 }
  ],
  "startFromIndex": 0
}
```

**`PrintStatusMessage`** (`print.status`) :
```json
{
  "jobId": "12345678-1234-1234-1234-123456789abc",
  "status": "printing",
  "printed": 1,
  "total": 3,
  "error": null
}
```

---

## 4. API HTTP & endpoints de santé

### `JobSvc` (exposé derrière Caddy sous `/api/*`)
| Méthode | Route | Description |
| --- | --- | --- |
| `GET` | `/health` | Liveness probe (`200 OK`) |
| `GET` | `/ready` | Readiness probe : vérifie PostgreSQL, RabbitMQ, bucket S3 et listener `LISTEN/NOTIFY` (`200` / `503`) |
| `GET` | `/photos` | Liste paginée des miniatures `low/` (`limit` ≤ 100, `offset`) avec URLs pré-signées |
| `POST` | `/jobs` | Crée un job validé, le persiste et le publie sur `print.jobs` (`201 Created`) |
| `GET` | `/jobs` | Liste paginée des jobs non archivés (`status`, `limit` ≤ 100, `offset`, `sort=status`) |
| `GET` | `/jobs/{jobId}` | Détail d'un job : photos ordonnées, `url` (HD), `thumbnailUrl` (`low/`) et `error` |
| `PATCH` | `/jobs/{jobId}/archive` | Passe le job en `archived` et notifie via `pg_notify` (`204 No Content`) |
| `GET` | `/jobs/{jobId}/stream` | Flux SSE temps réel avec heartbeats `: keepalive` (15 s) |

### Autres probes internes
- **Caddy** : `GET :8080/health`
- **Frontend (Nginx)** : `GET :8080/health`
- **IngestSvc** : `GET :8081/health` (liveness) et `GET :8081/ready` (watcher actif + dossier `watch/` + bucket S3 joignable)

---

## 5. Observabilité & corrélation

- **Logs JSON structurés** : activés hors environnement `Development` sur `JobSvc`, `IngestSvc` et `PrintSvc` (horodatage UTC ISO-8601 + scopes inclus) et sur `Caddy`.
- **Traçabilité de bout en bout** :
  1. Le frontend attache un en-tête `X-Request-ID` unique à chaque requête HTTP (ou Caddy génère `{http.request.uuid}`).
  2. `JobSvc` propage ce `TraceIdentifier` dans ses logs, sa réponse HTTP et le champ AMQP `CorrelationId` du message `print.jobs`.
  3. `PrintSvc` propage ce `CorrelationId` dans ses logs et le renvoie sur chaque `print.status`.
  4. `PrintStatusConsumer` reprend le `CorrelationId` lors de la mise à jour en base.
