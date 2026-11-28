# Photo Stand — Monorepo (Association Éphémère)

Monorepo regroupant les services applicatifs .NET 8, les contrats partagés, l'interface kiosque React et l'infrastructure Docker du Photo Stand.

## Architecture & structure

```text
.
├── Stand.sln                              # Solution .NET 8 unifiée (contrats, services et tests)
├── docs/                                  # Documentation complète (fonctionnalités, architecture, Linux, dev)
├── .github/
│   ├── workflows/
│   │   ├── ci-dotnet.yml                  # Build, tests + couverture & validation Docker (.NET)
│   │   ├── ci-frontend.yml                # Audit, typecheck, lint, Vitest, Vite & Docker (frontend)
│   │   ├── ci-infra.yml                   # ShellCheck, Docker Compose (tous profils) & Caddyfile
│   │   └── release.yml                    # Publication GHCR + archive Windows PrintSvc (.zip + SHA-256)
│   └── dependabot.yml                     # Mises à jour automatiques (NuGet, npm, Actions, Docker)
├── services/
│   ├── Directory.Build.props              # Options .NET 8 partagées (Nullable, Deterministic, CI)
│   ├── Directory.Packages.props           # Gestion centralisée des versions NuGet (CPM)
│   ├── Stand.Contracts/                   # Contrats RabbitMQ, clés S3 et constantes partagées
│   ├── JobSvc/                            # API REST + SSE + Watchdog + Migrations PostgreSQL
│   ├── IngestSvc/                         # Watcher + Watermark + Resize + Upload S3 + probes :8081
│   └── PrintSvc/                          # Worker Windows + Spooler WMI (natif ou VM print-vm)
├── frontend/                              # Kiosque React / Vite / TypeScript (Nginx non-root :8080)
└── infra/                                 # Docker Compose, reverse-proxy Caddy, scripts et profils VM
```

## Documentation

Consulter le sommaire dans [`docs/README.md`](docs/README.md) :

- [Tour des fonctionnalités](docs/features.md)
- [Architecture technique & contrats](docs/architecture.md)
- [Compatibilité Linux & déploiement (`print-vm`)](docs/linux-compatibility.md)
- [Guide développeur, tests & CI/CD](docs/development.md)

## Démarrage rapide (Docker)

Consulter [infra/README.md](infra/README.md) pour la configuration des secrets (`.env`), le mode single-PC / double-PC et le profil `print-vm` sous Linux.

```bash
cd infra
./scripts/init-env.sh
docker compose up -d --build
```

### Builds Docker individuels

Les services .NET utilisent le dossier `services/` comme contexte de build (afin de partager `Stand.Contracts` et `Directory.Packages.props`) :

```bash
docker build -f services/JobSvc/Dockerfile services/
docker build -f services/IngestSvc/Dockerfile services/
docker build -f services/PrintSvc/Dockerfile.win-publish services/
docker build -f frontend/Dockerfile frontend/
```

## Développement & tests

### Services .NET 8

```bash
dotnet restore Stand.sln
dotnet build Stand.sln -c Release --no-restore
dotnet test Stand.sln -c Release --no-build
```

### Frontend (Node.js 22+)

```bash
cd frontend
npm ci
npm run typecheck
npm run lint
npm test
npm run build
```

## CI/CD & Releases

- Les workflows `ci-dotnet.yml`, `ci-frontend.yml` et `ci-infra.yml` sont filtrés par chemin (`paths:`) et utilisent `concurrency:` pour annuler automatiquement les exécutions obsolètes sur PR.
- Pousser un tag `vX.Y.Z` déclenche `release.yml` : publication des images GHCR (`stand-job-svc`, `stand-ingest-svc`, `stand-frontend`) et génération de l'archive complète `PrintSvc-vX.Y.Z-win-x64.zip` (+ `.sha256`) incluant le script d'installation Windows et l'exemple de configuration.
