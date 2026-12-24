#!/usr/bin/env python3
"""Read-only deployment acceptance: explicit HTTPS origins, no credentials or redirects."""
import argparse
import http.client
import json
import re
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

def strict_transport(headers):
    values = headers.get_all("Strict-Transport-Security", [])
    match = re.match(r"max-age=([0-9]{1,10})(?:;|$)", values[0].strip()) if len(values) == 1 else None
    return match is not None and int(match.group(1)) >= 31536000

def restrictive_policy(headers):
    values = headers.get_all("Content-Security-Policy", [])
    if len(values) != 1 or "," in values[0]:
        return False
    directives = {}
    for part in values[0].split(";"):
        tokens = part.split()
        if tokens:
            # Browsers keep the first occurrence of a directive; a repeated one is a mistake.
            if tokens[0].lower() in directives:
                return False
            directives[tokens[0].lower()] = [token.lower() for token in tokens[1:]]
    required = {"default-src": ["'none'"], "script-src": ["'self'"], "base-uri": ["'none'"],
                "form-action": ["'none'"], "frame-ancestors": ["'none'"], "object-src": ["'none'"]}
    if any(directives.get(name) != value for name, value in required.items()):
        return False
    # No directive, including finer-grained overrides, may name an external source or evaluation.
    return all(token in ("'self'", "'none'", "data:") or (name == "style-src" and token == "'unsafe-inline'")
               for name, tokens in directives.items() for token in tokens)

def nosniff(headers):
    return [value.strip().lower() for value in headers.get_all("X-Content-Type-Options", [])] == ["nosniff"]

def unique_json_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError()
        result[key] = value
    return result

def require_readiness(data, expected):
    # JSON's default decoder silently accepts duplicate keys; Python equality
    # also treats numeric 0/1 as booleans. Neither is valid readiness evidence.
    try:
        payload = json.loads(data.decode("utf-8"), object_pairs_hook=unique_json_object)
    except RecursionError:
        raise ValueError() from None
    if (not isinstance(payload, dict) or set(payload) != set(expected)
            or any(payload[key] is not value for key, value in expected.items())):
        raise ValueError()

def verify_admin(target, ca=None):
    admin = origin(target)
    context = ssl.create_default_context(cafile=ca)
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    def guarded(path, maximum=MAX_RESPONSE):
        status, headers, data = get(admin, context, path, maximum)
        if not strict_transport(headers) or not restrictive_policy(headers):
            raise ValueError()
        return status, headers, data
    status, headers, data = guarded("/", 256*1024)
    if (status != 200 or not no_store(headers)
            or headers.get_content_type() != "text/html"
            or b"/pwa/manifest.webmanifest" not in data
            or b"/pwa/register.js" not in data
            or headers.get("X-Content-Type-Options", "").lower() != "nosniff"
            or headers.get("X-Frame-Options", "").upper() != "DENY"
            or headers.get("Referrer-Policy", "").lower() != "no-referrer"):
        raise ValueError()
    status, headers, data = guarded("/pwa/manifest.webmanifest")
    if status != 200 or not no_store(headers) or headers.get_content_type() != "application/manifest+json":
        raise ValueError()
    manifest = json.loads(data)
    if not isinstance(manifest, dict) or any(manifest.get(k) != v for k,v in {
        "id":"/", "scope":"/", "start_url":"/", "display":"standalone"}.items()):
        raise ValueError()
    status, headers, data = guarded("/sw.js")
    if status != 200 or not no_store(headers) or headers.get_content_type() not in ("application/javascript", "text/javascript") or not data:
        raise ValueError()
    for path in ("/api/admin/auth/me", "/api/admin/profile", "/api/admin/organizations/current"):
        status, headers, _ = guarded(path)
        if status != 401 or not no_store(headers):
            raise ValueError()
    for path in ("/api/email/messages", "/api/health", "/api/ready", "/api/admin/unknown"):
        status, headers, _ = guarded(path)
        if status != 404 or not no_store(headers):
            raise ValueError()
    for path in ("/api/admin/auth/%6de", "/api/admin/auth/me?unexpected=synthetic"):
        status, headers, _ = guarded(path)
        if status != 400 or not no_store(headers):
            raise ValueError()
    return {"adminTls":True, "portalShell":True, "adminAuthenticationRequired":True,
            "adminPrivateRouteBoundary":True}

def verify_backend(target, ca):
    context = ssl.create_default_context(cafile=ca)
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    status, _, data = get(target, context, "/api/health")
    if status != 200 or data.strip() != b"Healthy":
        raise ValueError()
    status, headers, data = get(target, context, "/api/ready")
    if status != 200 or not no_store(headers):
        raise ValueError()
    require_readiness(data, {"ready": True})
    return context

def verify_bearer(target, context):
    status, headers, _ = get(target, context, "/api/email/messages/" + str(uuid.uuid4()))
    if status != 401 or not no_store(headers):
        raise ValueError()
    if not any(value.strip().lower() == "bearer" for value in headers.get_all("WWW-Authenticate", [])):
        raise ValueError()
    return headers

def app_service_target(host):
    if not re.fullmatch(r"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:[.][a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)?[.]azurewebsites[.]net",host):
        raise ValueError()
    if any(label in {"scm","privatelink"} for label in host.split(".")):
        raise ValueError()
    return host,443

def verify_acceptance(target, context, profile):
    if profile not in {"HealthOnly","DatabaseCheck","KeyRingCheck","ProxyCheck"}:
        raise ValueError()
    database_ready=profile=="DatabaseCheck"
    keyring_ready=profile=="KeyRingCheck"
    proxy_ready=profile=="ProxyCheck"
    expected={"ready":database_ready or keyring_ready or proxy_ready}
    if keyring_ready:
        expected["keyRingStartupVerified"]=True
    if proxy_ready:
        expected["proxyTransportVerified"]=True
    status, _, data = get(target,context,"/api/health")
    if status != 200 or data.strip() != b"Healthy":
        raise ValueError()
    status, headers, data = get(target,context,"/api/ready")
    if status != (200 if expected["ready"] else 503) or not no_store(headers):
        raise ValueError()
    require_readiness(data, expected)
    for path in ("/api/admin/profile","/api/admin/auth/me","/api/admin/organizations/current",
                 "/api/email/messages/"+str(uuid.uuid4())):
        status, _, _ = get(target,context,path)
        if status != 404:
            raise ValueError()
    return {"platformTls":True,"liveness":True,"databaseReadiness":database_ready,"keyRingStartupVerified":keyring_ready,"proxyTransportVerified":proxy_ready,"expectedProfile":profile,
            "adminRoutesDenied":True,"emailRoutesDenied":True,"privateNetworkVerified":False}

def verify_health_only(target, context):
    return verify_acceptance(target,context,"HealthOnly")

def verify_app_service(host, profile="HealthOnly"):
    target=app_service_target(host)
    context=ssl.create_default_context()
    context.minimum_version=ssl.TLSVersion.TLSv1_2
    return verify_acceptance(target,context,profile)

def verify(backend, backend_ca=None, edge=None, edge_ca=None, admin=None, admin_ca=None,
           email_backend=None, email_backend_ca=None):
    if (edge_ca and not edge) or (admin_ca and not admin) or (email_backend_ca and not email_backend):
        raise ValueError()
    # Resolve and compare all origin strings before making any request.
    origins = [origin(value) for value in (backend, edge, admin, email_backend) if value]
    if len(set(origins)) != len(origins):
        raise ValueError()
    upstream = origin(backend)
    upstream_context = verify_backend(upstream, backend_ca)
    result = {"backendTls": True, "liveness": True, "databaseReadiness": True}
    if email_backend:
        # Split topology: administrative backend must not map the email API,
        # and the email backend must not map the administrative API.
        email_target = origin(email_backend)
        email_context = verify_backend(email_target, email_backend_ca)
        status, _, _ = get(upstream, upstream_context, "/api/email/messages/" + str(uuid.uuid4()))
        if status != 404:
            raise ValueError()
        for path in ("/api/admin/profile", "/api/admin/auth/me"):
            status, _, _ = get(email_target, email_context, path)
            if status != 404:
                raise ValueError()
        verify_bearer(email_target, email_context)
        result.update(emailBackendTls=True, emailBackendReadiness=True,
                      splitBackendRoutes=True, emailBackendBearerRequired=True)
    if edge:
        public = origin(edge)
        context = ssl.create_default_context(cafile=edge_ca)
        context.minimum_version = ssl.TLSVersion.TLSv1_2
        for path in ("/api/admin/profile", "/api/ready"):
            status, headers, _ = get(public, context, path)
            if status != 404 or not strict_transport(headers) or not nosniff(headers):
                raise ValueError()
        # One unauthenticated GET consumes normal ingress admission. Do not
        # bypass rate limits or use a real message identifier or API key.
        headers = verify_bearer(public, context)
        if not strict_transport(headers) or not nosniff(headers):
            raise ValueError()
        result.update(edgeTls=True, privateRoutesDenied=True, bearerRequired=True)
    if admin:
        result.update(verify_admin(admin, admin_ca))
    return result

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode=parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--backend", help="private HTTPS origin")
    mode.add_argument("--app-service-host", help="explicit reviewed App Service default DNS hostname, no URL")
    parser.add_argument("--app-service-profile",choices=["HealthOnly","DatabaseCheck","KeyRingCheck","ProxyCheck"],help="expected acceptance profile; default HealthOnly")
    parser.add_argument("--backend-ca")
    parser.add_argument("--edge", help="optional public HTTPS origin")
    parser.add_argument("--edge-ca")
    parser.add_argument("--admin", help="optional separate private admin HTTPS origin")
    parser.add_argument("--admin-ca")
    parser.add_argument("--email-backend", help="optional isolated private email API HTTPS origin")
    parser.add_argument("--email-backend-ca")
    args = parser.parse_args()
    try:
        if args.app_service_host is not None:
            if any(value is not None for value in (args.backend_ca,args.edge,args.edge_ca,args.admin,args.admin_ca,args.email_backend,args.email_backend_ca)):
                raise ValueError()
            result=verify_app_service(args.app_service_host,args.app_service_profile or "HealthOnly")
        else:
            if args.app_service_profile is not None:
                raise ValueError()
            result = verify(args.backend, args.backend_ca, args.edge, args.edge_ca, args.admin, args.admin_ca, args.email_backend, args.email_backend_ca)
    except (OSError, ValueError, UnicodeError, http.client.HTTPException):
        print("TLS deployment acceptance failed; review private configuration.", file=sys.stderr)
        return 1
    print(json.dumps(result, separators=(",", ":")))
    return 0

if __name__ == "__main__":
    sys.exit(main())
