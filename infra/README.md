# Infrastructure — Photo Stand

Orchestration Docker Compose sécurisée du Photo Stand avec reverse-proxy **Caddy** unique, réseaux segmentés, gestion des secrets hors Git et support Single-PC / Double-PC / VM Windows (`print-vm`).

---

## 1. Architecture réseau & ports

Seul le reverse-proxy **Caddy** est exposé sur le réseau local (LAN) en mode Single-PC :

| Point d'entrée | Bind par défaut | Destination | Notes |
|---|---|---|---|
| **Caddy (HTTP)** | `0.0.0.0:${HTTP_PORT:-80}` | `/` → `frontend`, `/api/*` → `job-svc` (SSE), `/photostand/*` → `minio` (`GET`/`HEAD` uniquement) | Point d'entrée unique pour les tablettes et le PC stand |
| **RabbitMQ AMQP / UI** | `127.0.0.1:5672` / `127.0.0.1:15672` | `rabbitmq` | Localhost uniquement (PrintSvc Windows natif + admin) |
| **RustFS S3 / Console** | `127.0.0.1:9000` / `127.0.0.1:9001` | `minio` | Localhost uniquement (PrintSvc Windows natif + console) |
| **PostgreSQL 16** | *Non exposé sur l'hôte* | `postgres` (réseau interne `data_net`) | Accessible uniquement par `job-svc` et `pgadmin` |
| **pgAdmin** *(profil `tools`)* | `127.0.0.1:5050` | `pgadmin` | Désactivé par défaut |
| **VM Windows** *(profil `print-vm`)* | `127.0.0.1:8006` (noVNC) / `127.0.0.1:3389` (RDP) | `print-vm` | Protégée par `PRINT_VM_USERNAME` / `PRINT_VM_PASSWORD`, isolée de PostgreSQL |

### Segmentation des réseaux Docker
- `edge_net` : `caddy`, `frontend`, `job-svc`, `minio` (+ `pgadmin` si profil `tools`)
- `app_net` : `job-svc`, `ingest-svc`, `rabbitmq` (`rabbitmq.stand.local`), `minio` (`minio.stand.local`), `minio-init`, `rabbitmq-init`, `print-vm`
- `data_net` (`internal: true`) : `postgres`, `job-svc` (+ `pgadmin` si profil `tools`) — aucune sortie Internet, aucune exposition hôte

---

## 2. Démarrage Single-PC

### 2.1. Initialiser `.env` (secrets générés automatiquement)

```bash
cd infra
./scripts/init-env.sh
```

Ce script crée `infra/.env` en mode `0600` (ignoré par Git), génère des mots de passe aléatoires forts, détecte automatiquement `PUID`/`PGID` et prépare `volumes/capture/<STAND_ID>/{watch,processed,failed}`.

Éditer `infra/.env` pour renseigner :
- `PUBLIC_HOST` : `localhost` en dev local seul, ou l'IP LAN du PC (ex. `192.168.1.50`) pour l'accès depuis des tablettes.
- `COMPOSE_PROFILES` :
  - Hôte Windows natif : `primary` (lancer ensuite `services/PrintSvc/scripts/install-windows.ps1` sur l'hôte)
  - Hôte Linux avec imprimante USB (ex. Fujifilm DX100) : `primary,print-vm`

### 2.2. Lancer la stack

```bash
docker compose up -d --build
```

Activer ponctuellement **pgAdmin** (`http://127.0.0.1:5050`) :

```bash
docker compose --profile tools up -d pgadmin
```

---

## 3. Mode Double-PC (Stand A principal + Stand B secondaire)

Le PC A héberge toute la stack principale (`primary`) ; le PC B héberge uniquement `ingest-svc` (`secondary`, plus éventuellement `print-vm` si PC B dispose de sa propre imprimante).

### Sur PC A (ex. `192.168.1.50`)
1. Dans `infra/.env`, définir :
   ```dotenv
   COMPOSE_PROFILES=primary
   STAND_ID=stand-a
   PUBLIC_HOST=192.168.1.50
   LAN_BIND_IP=192.168.1.50
   ```
2. Lancer avec l'override double-PC (qui expose S3 `:9000` et RabbitMQ `:5672` **uniquement sur `LAN_BIND_IP`**) :
   ```bash
   docker compose -f docker-compose.yml -f docker-compose.double-pc.yml up -d --build
   ```

### Sur PC B (Stand secondaire)
1. Copier `infra/.env.example` en `infra/.env` et recopier les secrets `S3_ACCESS_KEY`, `S3_SECRET_KEY` (et `RABBITMQ_USER`, `RABBITMQ_PASS` si impression depuis PC B) depuis PC A :
   ```dotenv
   COMPOSE_PROFILES=secondary
   STAND_ID=stand-b
   STORAGE_ENDPOINT=192.168.1.50:9000
   # Si secondary,print-vm :
   # PRINT_BROKER_HOST=192.168.1.50
   # PRINT_STORAGE_ENDPOINT=192.168.1.50:9000
   ```
2. Lancer :
   ```bash
   docker compose up -d --build
   ```

---

## 4. Pilote imprimante (profil `print-vm`)

Les archives binaires de pilotes ne sont **pas** suivies dans Git (voir [print-vm/drivers/README.txt](print-vm/drivers/README.txt)).
Déposer l'archive Windows du pilote dans `infra/print-vm/drivers/` puis vérifier son empreinte SHA-256 avant de démarrer `print-vm`.

---

## 5. Simuler un appareil photo (mock-camera)

Pour tester la chaîne d'ingestion (`watch/` → `IngestSvc` → Watermark/Resize → S3 → `JobSvc` → Galerie) sans appareil photo branché :

### Via le script CLI (local, sans dépendance lourde)

```bash
# Générer 3 photos (paysage/portrait) et vérifier leur ingestion bout-en-bout (processed/ + /api/photos + S3)
./scripts/mock-camera.sh --count 3 --interval 2 --verify

# Mode déclencheur manuel (Entrée = photo, c = fichier corrompu, q = quitter)
./scripts/mock-camera.sh --interactive --verify

# Tester EXIF AutoOrient (rotation 90°) ou le rejet d'un fichier corrompu vers failed/
./scripts/mock-camera.sh --orientation exif-rotated --verify
./scripts/mock-camera.sh --corrupt --verify

# Rejouer de vraies photos depuis un dossier local
./scripts/mock-camera.sh --from /chemin/vers/photos --count 5 --verify
```

### Via le profil Docker optionnel `mock-camera` (avec mires HD Pillow)

```bash
docker compose --profile mock-camera run --rm mock-camera --count 3 --interval 2 --verify
```

### Mode faux appareil photo USB Linux visible dans `lsusb` (`--usb` + `gphoto2`)

Pour tester toute la chaîne USB Linux (`dummy_hcd` + `FunctionFS` → `lsusb` → `gphoto2 --capture-tethered` → `watch/` → `IngestSvc`) sans boîtier physique :

```bash
# Terminal 1 — Monte un vrai périphérique USB PTP virtuel (classe 06/01/01) visible dans lsusb
sudo ./scripts/mock-camera.sh --usb --interactive
# (ou automatique : sudo ./scripts/mock-camera.sh --usb --count 5 --interval 4)

# Vérifier qu'il apparaît bien dans lsusb et gphoto2 :
lsusb
gphoto2 --auto-detect

# Terminal 2 — Lance le tethering USB Linux (identique à un vrai reflex) vers watch/ :
./scripts/tether-linux.sh

# Ou tout-en-un (appareil USB virtuel + tethering gphoto2 automatique) :
sudo ./scripts/mock-camera.sh --usb --tether --count 5 --interval 4
```

*(Requiert un noyau Linux avec les modules `dummy_hcd`, `libcomposite` et `usb_f_fs` ; sur Debian/Ubuntu : `linux-modules-extra-$(uname -r)`.)*

---

## 6. Migration de données depuis l'ancien `stand-infra`

L'ancienne base utilisait un bind-mount `./volumes/db` sous `postgres:16` (Debian). Cette infrastructure utilise un volume nommé `postgres_data` sous `postgres:16.16-alpine`. Pour conserver des données existantes, effectuer un export/import logique via `pg_dump` / `pg_restore` (ne pas copier le répertoire binaire `PGDATA` entre glibc et musl).
