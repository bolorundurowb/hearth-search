#!/usr/bin/env bash
set -euo pipefail

IMAGE="${1:?Usage: $0 <image> [upgrade-image]}"
UPGRADE_IMAGE="${2:-$IMAGE}"
CONTAINER_NAME="hearth-smoke-$$"
VOLUME_NAME="hearth-smoke-data-$$"
HOST_PORT="${HEARTH_SMOKE_PORT:-14327}"

cleanup() {
  docker rm -f "$CONTAINER_NAME" >/dev/null 2>&1 || true
  docker volume rm -f "$VOLUME_NAME" >/dev/null 2>&1 || true
}
trap cleanup EXIT

wait_for_ready() {
  local url="http://127.0.0.1:${HOST_PORT}/health/ready"
  for _ in $(seq 1 30); do
    if curl -fsS "$url" >/dev/null 2>&1; then
      return 0
    fi
    sleep 1
  done
  echo "Container failed to become ready at $url" >&2
  docker logs "$CONTAINER_NAME" >&2 || true
  return 1
}

echo "=== 1. Verify non-root user and license files ==="
USER_ID="$(docker run --rm --entrypoint id "$IMAGE" -u)"
if [ "$USER_ID" = "0" ]; then
  echo "Expected non-root user, got UID 0" >&2
  exit 1
fi
echo "Running as unprivileged UID $USER_ID"

docker run --rm --entrypoint test "$IMAGE" -f /app/LICENSE
docker run --rm --entrypoint test "$IMAGE" -f /app/wwwroot/notices.txt

echo "=== 2. Verify no credentials in image configuration ==="
INSPECT_ENV="$(docker image inspect "$IMAGE" --format '{{json .Config.Env}}')"
if echo "$INSPECT_ENV" | grep -Eiq '(TOKEN|SECRET|PASSWORD|API_KEY)'; then
  echo "Sensitive environment variable detected in image config: $INSPECT_ENV" >&2
  exit 1
fi

echo "=== 3. Start container with persistent volume ==="
docker volume create "$VOLUME_NAME" >/dev/null
docker run -d \
  --name "$CONTAINER_NAME" \
  -p "127.0.0.1:${HOST_PORT}:4327" \
  -v "${VOLUME_NAME}:/data" \
  "$IMAGE" >/dev/null

wait_for_ready

echo "=== 4. Verify health, UI, AGPL source link, notices and search ==="
curl -fsS "http://127.0.0.1:${HOST_PORT}/health/live" >/dev/null
curl -fsS "http://127.0.0.1:${HOST_PORT}/health/ready" >/dev/null
curl -fsS "http://127.0.0.1:${HOST_PORT}/" | grep -qi "Hearth Search"
curl -fsS "http://127.0.0.1:${HOST_PORT}/notices.txt" >/dev/null

SETTINGS_JSON="$(curl -fsS "http://127.0.0.1:${HOST_PORT}/api/settings")"
echo "$SETTINGS_JSON" | grep -q '"source":"https://github.com/bolorundurowb/hearth-search/tree/'

SEARCH_JSON="$(curl -fsS "http://127.0.0.1:${HOST_PORT}/api/search?q=hearth")"
echo "$SEARCH_JSON" | grep -q '"query":"hearth"'

STATUS_JSON="$(curl -fsS "http://127.0.0.1:${HOST_PORT}/api/index/status")"
echo "$STATUS_JSON" | grep -q '"rebuilding":'

echo "=== 5. Verify persistent data files exist in /data ==="
docker exec "$CONTAINER_NAME" test -f /data/db/hearth.db
docker exec "$CONTAINER_NAME" test -d /data/index

echo "=== 6. Verify graceful shutdown ==="
docker stop -t 20 "$CONTAINER_NAME" >/dev/null
EXIT_CODE="$(docker inspect "$CONTAINER_NAME" --format '{{.State.ExitCode}}')"
if [ "$EXIT_CODE" != "0" ] && [ "$EXIT_CODE" != "143" ]; then
  echo "Unexpected exit code after graceful stop: $EXIT_CODE" >&2
  exit 1
fi
docker rm "$CONTAINER_NAME" >/dev/null

echo "=== 7. Verify volume persistence across container recreation / upgrade ==="
docker run -d \
  --name "$CONTAINER_NAME" \
  -p "127.0.0.1:${HOST_PORT}:4327" \
  -v "${VOLUME_NAME}:/data" \
  "$UPGRADE_IMAGE" >/dev/null

wait_for_ready
docker exec "$CONTAINER_NAME" test -f /data/db/hearth.db
docker exec "$CONTAINER_NAME" test -d /data/index
curl -fsS "http://127.0.0.1:${HOST_PORT}/api/search?q=hearth" | grep -q '"query":"hearth"'

echo "Smoke tests passed for $IMAGE (upgrade/restart verified with $UPGRADE_IMAGE)"
