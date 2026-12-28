#!/usr/bin/env bash
# The content store (001) against a real S3-compatible server (SeaweedFS) and the Azure Blob emulator (Azurite), over
# TLS with a certificate of this run. Loopback only, synthetic credentials and data, everything removed at the end.
# Needs Docker, the .NET SDK of global.json and openssl. Not Amazon S3 and not Azure.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$root"
seaweedfs="${SEAWEEDFS_IMAGE:-chrislusf/seaweedfs@sha256:99e4fa17c0e5e449e75faa67957a6216b4c342f9c5ab868474c25d5f028c3aef}"
azurite="${AZURITE_IMAGE:-mcr.microsoft.com/azure-storage/azurite@sha256:c26024d62bf4a5b88a40968afd217234c00e1fc9a4790dc6105d1ca7979f6eec}"
work="$(mktemp -d)"
s3="rystem-content-s3-$$"
blob="rystem-content-blob-$$"
cleanup() {
  docker rm -f -v "$s3" "$blob" >/dev/null 2>&1 || true
  rm -rf "$work"
}
trap cleanup EXIT

dotnet build tests/backend/Applications.Tests/Applications.Tests.csproj -c Release --nologo -v quiet

openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj '/CN=Content store lab' \
  -addext 'subjectAltName=DNS:localhost,IP:127.0.0.1' -addext 'basicConstraints=critical,CA:TRUE' \
  -keyout "$work/key.pem" -out "$work/cert.pem" >/dev/null 2>&1
# Readable by the containers' users; it protects nothing outside this run.
chmod 755 "$work"
chmod 644 "$work/key.pem"
cat > "$work/s3.json" <<'JSON'
{"identities":[{"name":"lab","credentials":[{"accessKey":"lab-access","secretKey":"lab-secret-key"}],
  "actions":["Admin","Read","Write","List"]}]}
JSON

docker run -d --name "$s3" -p 127.0.0.1::8334 -v "$work:/lab:ro" "$seaweedfs" server -ip.bind=0.0.0.0 -dir=/data \
  -volume.max=20 -master.volumeSizeLimitMB=1024 -s3 -s3.config=/lab/s3.json -s3.port.https=8334 \
  -s3.cert.file=/lab/cert.pem -s3.key.file=/lab/key.pem >/dev/null
blob_key="$(openssl rand -base64 32)"
docker run -d --name "$blob" -p 127.0.0.1::10000 -v "$work:/lab:ro" -e AZURITE_ACCOUNTS="contentlab:$blob_key" \
  "$azurite" azurite-blob --blobHost 0.0.0.0 --cert /lab/cert.pem --key /lab/key.pem --inMemoryPersistence --skipApiVersionCheck >/dev/null

port() { docker port "$1" "$2" | head -1 | sed 's/.*://'; }
s3_url="https://localhost:$(port "$s3" 8334)"
blob_url="https://127.0.0.1:$(port "$blob" 10000)/contentlab"
for url in "$s3_url" "$blob_url"; do
  timeout 60 sh -c 'until curl --silent --output /dev/null --noproxy "*" --cacert "$1" "$2"; do sleep 0.5; done' \
    sh "$work/cert.pem" "$url"
done
# The S3 gateway answers before its storage can take objects.
sleep 5

# This process trusts the certificate of this run and nothing else.
SSL_CERT_FILE="$work/cert.pem" NO_PROXY="localhost,127.0.0.1" TEST_S3_ENDPOINT="$s3_url" TEST_BLOB_ENDPOINT="$blob_url" \
  TEST_BLOB_KEY="$blob_key" \
  dotnet test tests/backend/Applications.Tests/Applications.Tests.csproj --no-build -c Release \
  --filter "FullyQualifiedName~ContentBackendLabTests"
echo "Content store lab passed against SeaweedFS and Azurite."
