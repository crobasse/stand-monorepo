# Documentation — Photo Stand (Association Éphémère)

Bienvenue dans la documentation du monorepo **Photo Stand**. Ce projet fournit une chaîne complète de prise de vue, traitement d'images (watermark & miniatures), sélection kiosque sur tablette/PC et impression photo physique en temps réel pour les événements de l'Association Éphémère.

## Sommaire

| Document | Contenu | Public cible |
| --- | --- | --- |
| [**Tour des fonctionnalités**](features.md) | Parcours complet d'une photo, galerie kiosque, tickets, suivi SSE temps réel, relance, watchdog et modes multi-stands | Opérateurs, membres asso, nouveaux arrivants |
| [**Architecture & Contrats**](architecture.md) | Schémas de flux, services .NET/React, API REST & SSE, contrats RabbitMQ/S3 (`Stand.Contracts`), sécurité réseau et observabilité | Développeurs, reviewers |
| [**Compatibilité Linux & Déploiement**](linux-compatibility.md) | Matrice de support Linux/Windows, impression USB sous Linux via KVM (`print-vm`), tethering photo et modes Single/Double-PC | Responsables infra / régie événement |
| [**Développement, Tests & CI/CD**](development.md) | Installation locale, gestion centralisée NuGet, migrations EF Core, tests (223 tests), workflows GitHub Actions et releases | Développeurs, mainteneurs |

## Documentation spécifique par module

- Infrastructure Docker Compose, Caddy & scripts VM : [`infra/README.md`](../infra/README.md)
- Service d'orchestration API/SSE/Watchdog : [`services/JobSvc/README.md`](../services/JobSvc/README.md)
- Service d'ingestion & watermarking : [`services/IngestSvc/README.md`](../services/IngestSvc/README.md)
- Service d'impression Windows : [`services/PrintSvc/README.md`](../services/PrintSvc/README.md)
- Interface kiosque React/Vite : [`frontend/README.md`](../frontend/README.md)
