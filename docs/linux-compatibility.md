# Compatibilité Linux & Guide de déploiement

**Oui, le projet est pleinement exploitable sous Linux** (y compris NixOS, Ubuntu, Debian, Arch, Fedora) — c'est même l'environnement cible principal de la stack Docker.

Un seul composant dépend de Windows pour le pilotage physique de l'imprimante (`PrintSvc`), et le projet embarque une solution intégrée clé en main via **KVM + USB passthrough** (profil `print-vm`).

---

## 1. Matrice de compatibilité par composant

| Composant | Linux natif ? | Détails |
| --- | --- | --- |
| **Caddy, PostgreSQL 16, RabbitMQ 4.4, RustFS S3, pgAdmin** | **Oui (100 %)** | Conteneurs Linux Alpine |
| **`IngestSvc`** (.NET 8 + ImageSharp) | **Oui (100 %)** | Conteneur Linux `aspnet:8.0`, support `PUID`/`PGID` pour les permissions fichiers |
| **`JobSvc`** (.NET 8 Minimal API) | **Oui (100 %)** | Conteneur Linux `aspnet:8.0` |
| **`frontend`** (React / Nginx non-root) | **Oui (100 %)** | Conteneur Linux `nginx-unprivileged`, utilisable depuis tout navigateur (Linux, Windows, iPadOS, Android) |
| **`Stand.Contracts` & tests unitaires** | **Oui (100 %)** | Les 223 tests (.NET + Vitest) tournent nativement sous Linux |
| **`PrintSvc`** (impression physique) | **Via VM Windows KVM (`print-vm`)** | Utilise `System.Drawing.Common` (`PrintDocument`), WMI (`Win32_PrintJob`) et les pilotes constructeurs Windows propriétaires (ex. Fujifilm DX100) |

> [!NOTE]
> `PrintSvc` compile et passe ses 73 tests unitaires nativement sous Linux (via l'abstraction `IPrintDispatcher` / `UnsupportedOsPrintDispatcher`), mais l'envoi effectif vers le spooler imprimante requiert Windows.

---

## 2. Faire tourner tout le stand sur un PC Linux (`primary,print-vm`)

Le profil `print-vm` dans [`infra/docker-compose.yml`](../infra/docker-compose.yml) automatise deux conteneurs dédiés à Linux :
1. **`print-svc-builder`** : cross-compile `PrintSvc` en binaire Windows autonome (`win-x64`) depuis Linux et génère `appsettings.local.json` à partir des variables `.env` via `jq`.
2. **`print-vm`** (`dockurr/windows`) : démarre une VM Windows 10/11 via **KVM**, passe l'imprimante USB directement à la VM, puis exécute les scripts OEM (`infra/print-vm/oem/`) pour installer et synchroniser le service `PrintSvc`.

### 2.1. Prérequis sur l'hôte Linux
- Docker Engine + plugin `docker compose` v2+
- Virtualisation matérielle activée dans le BIOS/UEFI (**Intel VT-x** ou **AMD-V**) et module noyau KVM présent :
  ```bash
  ls -l /dev/kvm /dev/net/tun /dev/bus/usb
  ```
- Ressources recommandées : au moins **8 Go de RAM** (dont `4G` alloués à `print-vm`) et **50 Go d'espace disque** libres (`PRINT_VM_DISK=40G`).

### 2.2. Identifier l'imprimante USB
Brancher l'imprimante et repérer son `vendorid:productid` :
```bash
lsusb
# Exemple Fujifilm DX100 : ID 04cb:5007 Fuji Photo Film Co., Ltd.
```
Renseigner dans `infra/.env` :
```dotenv
PRINTER_USB_ARGS=-device usb-host,vendorid=0x04cb,productid=0x5007
```

### 2.3. Déposer le pilote Windows de l'imprimante
Les archives binaires de pilotes ne sont pas stockées dans Git. Placer l'archive constructeur dans `infra/print-vm/drivers/` (voir [`infra/print-vm/drivers/README.txt`](../infra/print-vm/drivers/README.txt) pour le nom attendu et l'empreinte SHA-256).

### 2.4. Initialiser et démarrer
```bash
cd infra
./scripts/init-env.sh
```
Dans `infra/.env`, ajuster :
```dotenv
COMPOSE_PROFILES=primary,print-vm
PUBLIC_HOST=<IP_LAN_DU_PC>   # ou localhost en test local
```
Puis lancer :
```bash
docker compose up -d --build
```
L'écran de la VM Windows reste accessible localement (uniquement depuis la machine hôte) sur `http://127.0.0.1:8006` (noVNC) ou `127.0.0.1:3389` (RDP) pour vérifier/installer le pilote imprimante lors du premier démarrage.

---

## 3. Capture photo (tethering) sous Linux

`IngestSvc` n'est couplé à aucun logiciel propriétaire d'appareil photo : il surveille simplement le dossier `infra/volumes/capture/<STAND_ID>/watch/` (avec les permissions de l'utilisateur Linux détectées via `PUID`/`PGID`).

Options courantes sous Linux pour alimenter ce dossier :
- **CLI léger** : `gphoto2 --capture-tethered --filename "infra/volumes/capture/stand-a/watch/%Y%m%d_%H%M%S_%f.%C"`
- **Interface graphique** : Darktable (mode prise de vue connectée) ou Entangle, pointés vers `watch/`
- **Carte SD / Wi-Fi boîtier** : copie ou synchronisation `rsync` / FTP local vers un fichier temporaire renommé atomiquement en `.jpg` dans `watch/`.

---

## 4. Comparatif des topologies OS possibles

| Scénario | Avantages | Contraintes |
| --- | --- | --- |
| **100 % Linux + `print-vm`** *(recommandé sur machine Linux)* | Tout est géré par `docker compose`, isolé, reproductible ; pas besoin de dual-boot | Nécessite `/dev/kvm` et ~4 Go RAM / 40 Go disque pour la VM |
| **Hybride : Serveur Linux + PC Windows d'impression** | Aucune VM sur Linux (`COMPOSE_PROFILES=primary` + `docker-compose.double-pc.yml`) ; `PrintSvc` tourne nativement sur le PC Windows branché à l'imprimante | Nécessite 2 machines sur le même LAN |
| **Single-PC Windows** | `PrintSvc` en service Windows natif (`install-windows.ps1`), pas de VM imbriquée | Nécessite Docker Desktop / WSL2 sur Windows |

---

## 5. Piste d'évolution pour un mode 100 % Linux sans VM (CUPS)

Si le stand passe un jour sur une imprimante disposant d'un pilote **CUPS** natif sous Linux (ex. imprimantes thermiques DNP / Mitsubishi supportées par `gutenprint` / `selphy_go`), l'architecture de `PrintSvc` est déjà prête : il suffira d'ajouter une implémentation Linux derrière [`IPrintDispatcher`](../services/PrintSvc/src/PrintSvc/Printer/IPrintDispatcher.cs) (appel `lp` / IPP) et [`IPrintQueueTracker`](../services/PrintSvc/src/PrintSvc/Printer/IPrintQueueTracker.cs) (`lpstat` / IPP Get-Job-Attributes), sans modifier `Worker.cs`, `JobSvc`, `IngestSvc` ni le `frontend`.
