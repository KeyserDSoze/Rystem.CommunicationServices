#!/usr/bin/env python3
"""Read-only deployment acceptance: explicit HTTPS origins, no credentials or redirects."""
import argparse
import http.client
import json
import ssl
import sys
import urllib.parse
import uuid

MAX_RESPONSE = 8192
TIMEOUT = 5

def origin(value):
    parsed = urllib.parse.urlsplit(value)
    if (parsed.scheme != "https" or not parsed.hostname or parsed.username is not None
            or parsed.password is not None or parsed.path not in ("", "/")
            or parsed.query or parsed.fragment or any(c.isspace() for c in value)):
        raise ValueError()
    return parsed.hostname, parsed.port or 443

def get(target, context, path):
    conn = http.client.HTTPSConnection(*target, timeout=TIMEOUT, context=context)
    try:
        conn.request("GET", path, headers={"Accept": "application/json, text/plain",
                                         "Connection": "close"})
        response = conn.getresponse()
        # Only read a bounded prefix. Do not follow redirects or print contents.
        data = response.read(MAX_RESPONSE + 1)
        if len(data) > MAX_RESPONSE:
            raise ValueError()
        return response.status, response.headers, data
    finally:
        conn.close()

def no_store(headers):
    return any(part.strip().lower() == "no-store"
               for value in headers.get_all("Cache-Control", [])
               for part in value.split(","))

def verify(backend, backend_ca=None, edge=None, edge_ca=None):
    if edge_ca and not edge:
        raise ValueError()
    upstream = origin(backend)
    upstream_context = ssl.create_default_context(cafile=backend_ca)
    upstream_context.minimum_version = ssl.TLSVersion.TLSv1_2
    status, _, data = get(upstream, upstream_context, "/api/health")
    if status != 200 or data.strip() != b"Healthy":
        raise ValueError()
    status, headers, data = get(upstream, upstream_context, "/api/ready")
    if status != 200 or not no_store(headers) or json.loads(data) != {"ready": True}:
        raise ValueError()
    result = {"backendTls": True, "liveness": True, "databaseReadiness": True}
    if edge:
        public = origin(edge)
        context = ssl.create_default_context(cafile=edge_ca)
        context.minimum_version = ssl.TLSVersion.TLSv1_2
        for path in ("/api/admin/profile", "/api/ready"):
            status, _, _ = get(public, context, path)
            if status != 404:
                raise ValueError()
        # One unauthenticated GET consumes normal ingress admission. Do not
        # bypass rate limits or use a real message identifier or API key.
        status, headers, _ = get(public, context, "/api/email/messages/" + str(uuid.uuid4()))
        if status != 401 or not no_store(headers):
            raise ValueError()
        challenges = headers.get_all("WWW-Authenticate", [])
        if not any(value.strip().lower() == "bearer" for value in challenges):
            raise ValueError()
        result.update(edgeTls=True, privateRoutesDenied=True, bearerRequired=True)
    return result

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--backend", required=True, help="private HTTPS origin")
    parser.add_argument("--backend-ca")
    parser.add_argument("--edge", help="optional public HTTPS origin")
    parser.add_argument("--edge-ca")
    args = parser.parse_args()
    try:
        result = verify(args.backend, args.backend_ca, args.edge, args.edge_ca)
    except (OSError, ValueError, UnicodeError, http.client.HTTPException):
        print("TLS deployment acceptance failed; review private configuration.", file=sys.stderr)
        return 1
    print(json.dumps(result, separators=(",", ":")))
    return 0

if __name__ == "__main__":
    sys.exit(main())
