#!/usr/bin/env bash
# The scanner adapter against a real clamd with the platform's limits (infra/azure/images/clamav.Dockerfile), with the
# signatures that come with the image: nothing is downloaded from the ClamAV mirrors. Loopback only, synthetic data,
# everything removed at the end. Needs Docker, about 2 GiB of free memory and the .NET SDK of global.json.
# CLAMAV_LAB_IMAGE=<image> runs the same tests against another clamd image.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$root"
name="rystem-clamav-lab-$$"
built="rystem-clamav-lab:$$"
cleanup() {
  docker rm -f -v "$name" >/dev/null 2>&1 || true
  docker image rm "$built" >/dev/null 2>&1 || true
}
trap cleanup EXIT

dotnet build tests/backend/Applications.Tests/Applications.Tests.csproj -c Release --nologo -v quiet

image="${CLAMAV_LAB_IMAGE:-}"
if [ -z "$image" ]; then
  docker build -q -f infra/azure/images/clamav.Dockerfile -t "$built" infra/azure/images >/dev/null
  image="$built"
fi
docker run -d --name "$name" -p 127.0.0.1::3310 --user 100:101 --read-only --cap-drop ALL \
  --security-opt no-new-privileges --tmpfs /tmp:size=1g,uid=100,gid=101 --entrypoint clamd "$image" --foreground >/dev/null
address="$(docker port "$name" 3310/tcp | head -1)"
echo "Loading the signatures..."
ready() { printf 'zPING\0' | timeout 2 nc "${address%:*}" "${address##*:}" 2>/dev/null | grep -q PONG; }
for attempt in $(seq 1 150); do
  ready && break
  if [ "$attempt" = 150 ] || [ "$(docker inspect -f '{{.State.Running}}' "$name")" != true ]; then
    echo "clamd did not start:" >&2
    docker logs "$name" 2>&1 | tail -20 >&2
    exit 1
  fi
  sleep 2
done
docker exec "$name" clamd --version

TEST_CLAMD="$address" dotnet test tests/backend/Applications.Tests/Applications.Tests.csproj --no-build -c Release \
  --filter "FullyQualifiedName~ClamdContentScannerTests"
echo "Scanner lab passed."
