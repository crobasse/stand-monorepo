#!/usr/bin/env sh
set -eu

SCRIPT_DIR="$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)"
INFRA_DIR="$(CDPATH='' cd -- "$SCRIPT_DIR/.." && pwd)"
ENV_EXAMPLE="$INFRA_DIR/.env.example"
ENV_FILE="$INFRA_DIR/.env"

FORCE=0
if [ "${1:-}" = "--force" ]; then
  FORCE=1
fi

if [ -f "$ENV_FILE" ] && [ "$FORCE" -ne 1 ]; then
  echo "ERROR: $ENV_FILE already exists. Pass --force to overwrite." >&2
  exit 1
fi

gen_secret() {
  if command -v od >/dev/null 2>&1 && [ -r /dev/urandom ]; then
    od -An -tx1 -N20 /dev/urandom | tr -d ' \t\n'
    echo
  elif command -v openssl >/dev/null 2>&1; then
    OPENSSL_CONF=/dev/null openssl rand -hex 20
  else
    LC_ALL=C tr -dc 'a-f0-9' </dev/urandom | head -c 40
    echo
  fi
}

PG_PASS="$(gen_secret)"
RMQ_PASS="$(gen_secret)"
S3_SECRET="$(gen_secret)"
VM_PASS="$(gen_secret)"
PGADMIN_PASS="$(gen_secret)"

HOST_UID="$(id -u)"
HOST_GID="$(id -g)"

(
  umask 077
  awk \
    -v pg_pass="$PG_PASS" \
    -v rmq_pass="$RMQ_PASS" \
    -v s3_secret="$S3_SECRET" \
    -v vm_pass="$VM_PASS" \
    -v pgadmin_pass="$PGADMIN_PASS" \
    -v uid="$HOST_UID" \
    -v gid="$HOST_GID" '
    /^POSTGRES_PASSWORD=/  { print "POSTGRES_PASSWORD=" pg_pass; next }
    /^RABBITMQ_PASS=/      { print "RABBITMQ_PASS=" rmq_pass; next }
    /^S3_SECRET_KEY=/      { print "S3_SECRET_KEY=" s3_secret; next }
    /^PRINT_VM_PASSWORD=/  { print "PRINT_VM_PASSWORD=" vm_pass; next }
    /^PGADMIN_PASSWORD=/   { print "PGADMIN_PASSWORD=" pgadmin_pass; next }
    /^PUID=/               { print "PUID=" uid; next }
    /^PGID=/               { print "PGID=" gid; next }
    { print }
  ' "$ENV_EXAMPLE" > "$ENV_FILE"
)

chmod 600 "$ENV_FILE"

# Pre-create default capture directories owned by the host user (avoids root-owned bind mounts)
STAND_ID="$(awk -F= '/^STAND_ID=/{print $2; exit}' "$ENV_FILE")"
CAPTURE_DIR="$INFRA_DIR/volumes/capture/${STAND_ID:-stand-a}"
mkdir -p "$CAPTURE_DIR/watch" "$CAPTURE_DIR/processed" "$CAPTURE_DIR/failed"

echo "Created $ENV_FILE (mode 600) with generated secrets and PUID=$HOST_UID PGID=$HOST_GID."
echo "Prepared capture directories under $CAPTURE_DIR."
echo "Next steps:"
echo "  1. Edit $ENV_FILE and set PUBLIC_HOST (your PC LAN IP for tablets, or localhost for local dev)."
echo "  2. Run: cd $INFRA_DIR && docker compose up -d --build"
