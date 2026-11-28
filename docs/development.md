# Guide développeur, Tests & CI/CD

Ce guide explique comment configurer un environnement de développement local, exécuter les suites de tests et comprendre les pipelines automatisés du monorepo.

---

## 1. Prérequis

- **.NET 8 SDK** (`8.0.x`)
- **Node.js 22 LTS** & npm 10+
- **Docker Engine** & **Docker Compose v2+** (pour la stack locale PostgreSQL / RabbitMQ / RustFS / Caddy)
- *(Optionnel)* `shellcheck` et `jq` pour valider localement les scripts shell

---

## 2. Organisation du monorepo

```text
stand-monorepo/
├── Stand.sln                        # Solution .NET 8 unifiée (4 libs/services + 4 suites de tests)
├── .editorconfig                    # Règles de formatage communes
├── docs/                            # Documentation projet
├── .github/
│   ├── workflows/                   # CI/CD filtrés par chemin + workflow Release
│   └── dependabot.yml               # Mises à jour hebdomadaires (groupées, LTS-safe)
├── services/
│   ├── Directory.Build.props        # Propriétés MSBuild communes (net8.0, Nullable, Deterministic)
│   ├── Directory.Packages.props     # Central Package Management (versions NuGet uniques)
│   ├── .dockerignore                # Contexte Docker partagé pour les services .NET
│   ├── Stand.Contracts/             # Contrats RabbitMQ, S3 et statuts partagés
│   ├── JobSvc/                      # API REST + SSE + Watchdog + EF Core
│   ├── IngestSvc/                   # Watcher + Watermark + Resize + S3
│   └── PrintSvc/                    # Worker d'impression Windows
├── frontend/                        # Application kiosque React 19 + Vite 8 + TypeScript strict
└── infra/                           # Docker Compose, Caddy, scripts d'init & OEM print-vm
```

---

## 3. Lancer en développement local

### 3.1. Dépendances d'infrastructure (PostgreSQL, RabbitMQ, S3)
```bash
cd infra
./scripts/init-env.sh
docker compose up -d postgres rabbitmq rabbitmq-init minio minio-init
```
> En local, RabbitMQ est exposé sur `127.0.0.1:5672` (`15672` pour l'UI) et RustFS S3 sur `127.0.0.1:9000` (`9001` pour la console).

### 3.2. Services .NET 8
Chaque service charge `appsettings.json`, puis `appsettings.local.json` (gitignoré, optionnel), puis les variables d'environnement (prioritaires sur tout).

```bash
# Restaurer et compiler toute la solution
dotnet restore Stand.sln
dotnet build Stand.sln -c Release --no-restore

# Lancer un service individuellement
dotnet run --project services/JobSvc/src/JobSvc
dotnet run --project services/IngestSvc/src/IngestSvc
dotnet run --project services/PrintSvc/src/PrintSvc
```

#### Gestion des versions NuGet (Central Package Management)
Toutes les versions NuGet sont déclarées **uniquement** dans [`services/Directory.Packages.props`](../services/Directory.Packages.props). Ne pas mettre d'attribut `Version="..."` dans les `.csproj` individuels.

#### Migrations EF Core (`JobSvc`)
```bash
dotnet ef migrations add <NomMigration> \
  --project services/JobSvc/src/JobSvc/JobSvc.csproj
```
Les migrations sont appliquées automatiquement au démarrage de `JobSvc` (avec gestion des migrations en attente).

### 3.3. Frontend (React + Vite)
Créer `frontend/.env.local` (gitignoré) :
```dotenv
VITE_JOB_SERVICE_URL=http://localhost:8080
VITE_PHOTO_REFRESH_INTERVAL=10000
```
Puis lancer :
```bash
cd frontend
npm ci
npm run dev
```
Le fichier [`frontend/public/env-config.js`](../frontend/public/env-config.js) évite les erreurs 404 en dev ; en production Docker, `/tmp/env-config.js` est généré dynamiquement au démarrage via `jq`.

---

## 4. Exécuter les tests & vérifications

### Suite .NET (**205 tests**)
```bash
dotnet test Stand.sln -c Release
```
Répartition :
- `Stand.Contracts.Tests` : **16 tests** (sérialisation JSON round-trip, champs requis, helpers S3/RabbitMQ)
- `JobSvc.Tests` : **80 tests** (endpoints REST, validation, SSE, `PrintStatusConsumer` + DLQ, `StuckJobsWatchdog`, machine à états, `JobStatusListener`)
- `PrintSvc.tests` : **73 tests** (`Worker` ACK/NACK, `PhotoDownloader`, `ResultPublisher`, `SpoolerStatusEvaluator`, `PrintTools`, précédence de configuration)
- `IngestSvc.Tests` : **36 tests** (`Worker`, `PhotoUploader` + rollback, `PhotoWatermarker`, `PhotoResizer`, `PhotoNamer`)

### Suite Frontend (**18 tests**)
```bash
cd frontend
npm run typecheck   # tsc -b (strict: true)
npm run lint        # ESLint (0 erreur, 0 warning)
npm test            # Vitest + Testing Library
npm run build       # Build production Vite
npm audit --omit=dev --audit-level=high
```

### Simuler un appareil photo (test bout-en-bout de l'ingestion)

Sans appareil photo branché, utilisez le simulateur [`infra/scripts/mock-camera.sh`](../infra/scripts/mock-camera.sh) (qui génère de vraies photos JPEG 1800×1200 / 1200×1800 ou rejoue un dossier `--from`) ou le profil Docker optionnel `mock-camera` :

```bash
# 3 prises de vue avec vérification automatique (watch/ -> processed/ -> /api/photos -> téléchargement S3)
./infra/scripts/mock-camera.sh --count 3 --interval 2 --verify

# Mode déclencheur manuel (Entrée = photo, c = fichier corrompu, q = quitter)
./infra/scripts/mock-camera.sh --interactive --verify

# Alternative 100 % Docker (mires HD avec texte via Pillow)
docker compose -f infra/docker-compose.yml --profile mock-camera run --rm mock-camera --count 3 --verify
```

### Validation Infra & Scripts
```bash
shellcheck infra/scripts/init-env.sh frontend/docker-entrypoint.sh services/PrintSvc/scripts/export-win-dist.sh

for profile in "primary" "primary,tools" "primary,print-vm" "secondary" "secondary,print-vm"; do
  S3_SECRET_KEY=dummy LAN_BIND_IP=127.0.0.1 COMPOSE_PROFILES="$profile" \
    docker compose --env-file /dev/null -f infra/docker-compose.yml config --quiet
done
```

### Builds Docker individuels
Les services .NET utilisent `services/` comme contexte de build :
```bash
docker build -f services/JobSvc/Dockerfile services/
docker build -f services/IngestSvc/Dockerfile services/
docker build -f services/PrintSvc/Dockerfile.win-publish services/
docker build -f frontend/Dockerfile frontend/
```

---

## 5. CI/CD & Releases (GitHub Actions)

| Workflow | Déclencheur | Vérifications / Artefacts |
| --- | --- | --- |
| [`ci-dotnet.yml`](../.github/workflows/ci-dotnet.yml) | PR / push sur `services/**`, `Stand.sln` | Restore (cache NuGet), build Release, tests + couverture XPlat, validation Docker Buildx des 3 services |
| [`ci-frontend.yml`](../.github/workflows/ci-frontend.yml) | PR / push sur `frontend/**` | `npm ci`, `npm audit --omit=dev`, `typecheck`, `lint`, `vitest`, `vite build`, validation Docker Buildx |
| [`ci-infra.yml`](../.github/workflows/ci-infra.yml) | PR / push sur `infra/**`, scripts `.sh` | `shellcheck`, validation de tous les profils `docker compose` (dont double-PC), `caddy validate` |
| [`release.yml`](../.github/workflows/release.yml) | Tag `v*.*.*` ou manuel | Re-vérifie `.NET` + `frontend`, publie `stand-job-svc`, `stand-ingest-svc`, `stand-frontend` sur **GHCR**, et publie l'archive `PrintSvc-vX.Y.Z-win-x64.zip` + `.sha256` dans la GitHub Release |

### Politique Dependabot ([`dependabot.yml`](../.github/dependabot.yml))
- Mises à jour **hebdomadaires**, avec regroupement des `minor`/`patch` séparé des `major`.
- Maintien automatique sur les branches LTS choisies : les montées majeures Docker `dotnet/*` (> 8.0), `node` (> 22), NuGet `.NET` (> 8.x), `SixLabors.ImageSharp >= 3.2.0` (licence build-time) et `eslint` 10 sont ignorées jusqu'à migration explicite.

### Convention de commits
Le dépôt suit **Conventional Commits** (`feat`, `fix`, `refactor`, `build`, `ci`, `chore`, `test`, `docs`) avec scopes par module (`infra`, `job-svc`, `ingest-svc`, `print-svc`, `frontend`, `contracts`, `docs`).
