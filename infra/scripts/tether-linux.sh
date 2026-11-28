#!/bin/sh
# Linux USB PTP tethering script for Photo Stand.
# Works identically with a real DSLR/mirrorless camera OR the virtual USB camera
# (`sudo ./infra/scripts/mock-camera.sh --usb`).
#
# Captures photos over USB via gphoto2 into a staging directory and moves them
# atomically into infra/volumes/capture/<STAND_ID>/watch/ so IngestSvc never
# reads partially written files.
set -eu

SCRIPT_DIR="$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)"
INFRA_DIR="$(CDPATH='' cd -- "$SCRIPT_DIR/.." && pwd)"
ENV_FILE="$INFRA_DIR/.env"

read_env_value() {
  key="$1"
  default_val="$2"
  if [ -f "$ENV_FILE" ]; then
    val="$(awk -F= -v k="$key" '$1 == k { sub(/^[^=]*=/, ""); print; exit }' "$ENV_FILE" | tr -d '\r')"
    if [ -n "$val" ]; then
      printf '%s' "$val"
      return
    fi
  fi
  printf '%s' "$default_val"
}

if ! command -v gphoto2 >/dev/null 2>&1; then
  echo "ERROR: gphoto2 is required for USB PTP tethering." >&2
  echo "  Debian/Ubuntu : sudo apt install gphoto2" >&2
  echo "  NixOS         : nix-shell -p gphoto2 --run \"$0 $*\"" >&2
  exit 1
fi

STAND_ID_VAL="${STAND_ID:-$(read_env_value "STAND_ID" "stand-a")}"
CAPTURE_DIR="${CAPTURE_DIR:-$INFRA_DIR/volumes/capture/$STAND_ID_VAL}"
WATCH_DIR="$CAPTURE_DIR/watch"
STAGING_DIR="$CAPTURE_DIR/.tether-staging"
HOOK_SCRIPT="$STAGING_DIR/move-to-watch.sh"

mkdir -p "$WATCH_DIR" "$STAGING_DIR"

cat > "$HOOK_SCRIPT" <<EOF
#!/bin/sh
set -eu
if [ "\${ACTION:-}" = "download" ] && [ -n "\${ARGUMENT:-}" ] && [ -f "\$ARGUMENT" ]; then
  base="\$(basename -- "\$ARGUMENT")"
  mv -f -- "\$ARGUMENT" "$WATCH_DIR/\$base"
  echo "[tether] Transféré vers watch/ : \$base"
fi
EOF
chmod 0755 "$HOOK_SCRIPT"

echo "[tether] Détection des appareils USB PTP (gphoto2 --auto-detect) :"
gphoto2 --auto-detect
echo "[tether] Écoute USB active -> $WATCH_DIR (Ctrl+C pour arrêter)"

exec gphoto2 \
  --capture-tethered \
  --filename "$STAGING_DIR/%Y%m%d_%H%M%S_%f.%C" \
  --hook-script "$HOOK_SCRIPT" \
  "$@"
