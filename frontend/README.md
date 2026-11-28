# Stand Frontend

Interface kiosque React + Vite + TypeScript pour le stand photo Éphémère. Permet aux opérateurs de parcourir les photos ingérées, composer un ticket d'impression et suivre l'avancement des jobs en temps réel via SSE.

## Rôle dans l'architecture

```mermaid
flowchart LR
    browser["Navigateur / Tablette"]
    caddy["Caddy (:80)"]
    frontend["frontend\n(Nginx non-root :8080)"]
    jobsvc["job-svc\n(Minimal API :8080)"]
    minio["RustFS / MinIO\n(:9000)"]

    browser --> caddy
    caddy -->|"/"| frontend
    caddy -->|"/api/*"| jobsvc
    caddy -->|"/{bucket}/* (GET/HEAD)"| minio
    jobsvc -->|"URLs pré-signées"| minio
```

## Prérequis

- Node.js 22+ pour le développement local
- Docker (via `infra/docker-compose.yml` en production)

## Configuration runtime & développement

### Développement local

Créez un fichier `.env.local` (non commité) dans `frontend/` :

```env
VITE_JOB_SERVICE_URL=http://localhost:8080
VITE_PHOTO_REFRESH_INTERVAL=10000
```

### Conteneur Docker (injection runtime)

Le conteneur exécute `nginxinc/nginx-unprivileged` (UID `101`, port `8080`, filesystem en lecture seule) et génère `/tmp/env-config.js` au démarrage via `jq` à partir des variables d'environnement :

| Variable | Description | Valeur par défaut |
| --- | --- | --- |
| `VITE_JOB_SERVICE_URL` | Préfixe ou URL de base de `job-svc` (`/api` derrière Caddy) | `""` |
| `VITE_PHOTO_REFRESH_INTERVAL` | Intervalle de polling des nouvelles photos (ms, ≥ 1000) | `10000` |

Endpoints exposés par Nginx :
- `GET /health` : probe de liveness (`200 ok`)
- `GET /env-config.js` : configuration runtime (`Cache-Control: no-store`)
- `GET /*` : SPA React (`try_files $uri $uri/ /index.html`)

## Commandes utiles

```bash
npm ci
npm run dev         # Serveur de développement Vite
npm run typecheck   # Vérification TypeScript stricte (tsc -b)
npm run lint        # Vérification ESLint
npm test            # Suite de tests unitaires & composants (Vitest)
npm run build       # Build de production (tsc -b && vite build)
```

## Contribution

Voir [CONTRIBUTING.md](CONTRIBUTING.md).
