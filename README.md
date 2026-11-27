# Photo Stand — Monorepo (Association Éphémère)

Monorepo regroupant les services applicatifs, le frontend et l'infrastructure Docker du Photo Stand.

## Structure

```text
.
├── Stand.sln                 # Solution .NET 8 unifiée (services + tests)
├── services/
│   ├── JobSvc/               # API REST + SSE + Watchdog + Migrations PostgreSQL
│   ├── IngestSvc/            # Worker FileSystemWatcher + Watermark + Resize + Upload S3
│   └── PrintSvc/             # Worker Windows + Spooler WMI (natif Windows ou VM print-vm)
├── frontend/                 # Application kiosque React / Vite / TypeScript
└── infra/                    # Docker Compose, Caddy reverse-proxy, assets et scripts VM
```

## Démarrage rapide

Consulter [infra/README.md](infra/README.md) pour la configuration des secrets (`.env`), le lancement single-PC / double-PC et le profil `print-vm` sous Linux.

```bash
cd infra
./scripts/init-env.sh
docker compose up -d --build
```

## Développement .NET

```bash
dotnet build Stand.sln
dotnet test Stand.sln
```
