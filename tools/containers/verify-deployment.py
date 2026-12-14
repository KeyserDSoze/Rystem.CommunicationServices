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

def get(target, context, path, maximum=MAX_RESPONSE):
    conn = http.client.HTTPSConnection(*target, timeout=TIMEOUT, context=context)
    try:
        conn.request("GET", path, headers={"Accept": "application/json, text/plain",
                                         "Connection": "close"})
        response = conn.getresponse()
        # Only read a bounded prefix. Do not follow redirects or print contents.
        data = response.read(maximum + 1)
        if len(data) > maximum:
            raise ValueError()
        return response.status, response.headers, data
    finally:
        conn.close()

def no_store(headers):
    return any(part.strip().lower() == "no-store"
               for value in headers.get_all("Cache-Control", [])
               for part in value.split(","))

def verify_admin(target, ca=None):
    admin = origin(target)
    context = ssl.create_default_context(cafile=ca)
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    status, headers, data = get(admin, context, "/", 256*1024)
    if (status != 200 or not no_store(headers)
            or headers.get_content_type() != "text/html"
            or b"/pwa/manifest.webmanifest" not in data
            or b"/pwa/register.js" not in data
            or headers.get("X-Content-Type-Options", "").lower() != "nosniff"
            or headers.get("X-Frame-Options", "").upper() != "DENY"
            or headers.get("Referrer-Policy", "").lower() != "no-referrer"):
        raise ValueError()
    status, headers, data = get(admin, context, "/pwa/manifest.webmanifest")
    if status != 200 or not no_store(headers) or headers.get_content_type() != "application/manifest+json":
        raise ValueError()
    manifest = json.loads(data)
    if not isinstance(manifest, dict) or any(manifest.get(k) != v for k,v in {
        "id":"/", "scope":"/", "start_url":"/", "display":"standalone"}.items()):
        raise ValueError()
    status, headers, data = get(admin, context, "/sw.js")
    if status != 200 or not no_store(headers) or headers.get_content_type() not in ("application/javascript", "text/javascript") or not data:
        raise ValueError()
    for path in ("/api/admin/auth/me", "/api/admin/profile", "/api/admin/organizations/current"):
        status, headers, _ = get(admin, context, path)
        if status != 401 or not no_store(headers):
            raise ValueError()
    for path in ("/api/email/messages", "/api/health", "/api/ready", "/api/admin/unknown"):
        status, headers, _ = get(admin, context, path)
        if status != 404 or not no_store(headers):
            raise ValueError()
    for path in ("/api/admin/auth/%6de", "/api/admin/auth/me?unexpected=synthetic"):
        status, headers, _ = get(admin, context, path)
        if status != 400 or not no_store(headers):
            raise ValueError()
    return {"adminTls":True, "portalShell":True, "adminAuthenticationRequired":True,
            "adminPrivateRouteBoundary":True}

def verify(backend, backend_ca=None, edge=None, edge_ca=None, admin=None, admin_ca=None):
    if (edge_ca and not edge) or (admin_ca and not admin):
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
    if admin:
        if origin(admin) == upstream or (edge and origin(admin) == origin(edge)):
            raise ValueError()
        result.update(verify_admin(admin, admin_ca))
    return result

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--backend", required=True, help="private HTTPS origin")
    parser.add_argument("--backend-ca")
    parser.add_argument("--edge", help="optional public HTTPS origin")
    parser.add_argument("--edge-ca")
    parser.add_argument("--admin", help="optional separate private admin HTTPS origin")
    parser.add_argument("--admin-ca")
    args = parser.parse_args()
    try:
        result = verify(args.backend, args.backend_ca, args.edge, args.edge_ca, args.admin, args.admin_ca)
    except (OSError, ValueError, UnicodeError, http.client.HTTPException):
        print("TLS deployment acceptance failed; review private configuration.", file=sys.stderr)
        return 1
    print(json.dumps(result, separators=(",", ":")))
    return 0

if __name__ == "__main__":
    sys.exit(main())
