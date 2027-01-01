#!/usr/bin/env bash
set -euo pipefail

GHCR_REF="${1:?Usage: $0 <ghcr-ref> <dockerhub-ref>}"
DOCKERHUB_REF="${2:?Usage: $0 <ghcr-ref> <dockerhub-ref>}"

echo "=== Inspecting manifests ==="
GHCR_INSPECT="$(docker buildx imagetools inspect "$GHCR_REF")"
DOCKERHUB_INSPECT="$(docker buildx imagetools inspect "$DOCKERHUB_REF")"

GHCR_DIGEST="$(echo "$GHCR_INSPECT" | awk '/^Digest:/ {print $2; exit}')"
DOCKERHUB_DIGEST="$(echo "$DOCKERHUB_INSPECT" | awk '/^Digest:/ {print $2; exit}')"

echo "GHCR digest:       $GHCR_DIGEST"
echo "Docker Hub digest: $DOCKERHUB_DIGEST"

if [ -z "$GHCR_DIGEST" ] || [ "$GHCR_DIGEST" != "$DOCKERHUB_DIGEST" ]; then
  echo "Manifest digest mismatch between GHCR and Docker Hub!" >&2
  exit 1
fi

for platform in "linux/amd64" "linux/arm64"; do
  if ! echo "$GHCR_INSPECT" | grep -q "Platform:.*$platform"; then
    echo "Missing platform $platform in GHCR manifest" >&2
    exit 1
  fi
  if ! echo "$DOCKERHUB_INSPECT" | grep -q "Platform:.*$platform"; then
    echo "Missing platform $platform in Docker Hub manifest" >&2
    exit 1
  fi
done

echo "=== Verifying pullability from both registries ==="
docker pull "$GHCR_REF" >/dev/null
docker pull "$DOCKERHUB_REF" >/dev/null

echo "Registry artifacts verified: identical multi-platform digest $GHCR_DIGEST"
