"""Tokens of a user-assigned identity from the service account token AKS projects into a pod.

The workload identity webhook sets AZURE_TENANT_ID, AZURE_FEDERATED_TOKEN_FILE and AZURE_AUTHORITY_HOST.
"""
import json
from pathlib import Path
import urllib.error
import urllib.parse
import urllib.request

PUBLIC_CLOUD = "https://login.microsoftonline.com/"


def token(client_id, scope, environ):
    authority = environ.get("AZURE_AUTHORITY_HOST") or PUBLIC_CLOUD
    body = urllib.parse.urlencode({
        "client_id": client_id,
        "scope": scope,
        "grant_type": "client_credentials",
        "client_assertion_type": "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
        "client_assertion": Path(environ["AZURE_FEDERATED_TOKEN_FILE"]).read_text(encoding="ascii").strip(),
    }).encode("ascii")
    url = f"{authority.rstrip('/')}/{environ['AZURE_TENANT_ID']}/oauth2/v2.0/token"
    try:
        with urllib.request.urlopen(urllib.request.Request(url, data=body), timeout=30) as response:
            return json.load(response)["access_token"]
    except urllib.error.HTTPError as error:
        # A new federated credential takes a while to be known; callers try again.
        status = error.code
        error.close()
        raise OSError(f"Entra ID refused the token request with status {status}.") from None
