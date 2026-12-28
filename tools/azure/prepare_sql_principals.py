#!/usr/bin/env python3
"""Offline review artifact for Entra PostgreSQL service-principal mappings."""
import argparse
import json
from pathlib import Path
import re
import stat
import sys
import uuid

ROLES = {
    "Postgres": "rystem_auth",
    "PostgresTenant": "rystem_tenant",
    "PostgresApiKeyIngress": "rystem_api_key_ingress",
    "PostgresApiKeyAuthentication": "rystem_api_key_auth",
    "PostgresApiKeySendAuthorization": "rystem_api_key_send",
    "PostgresEmailOutbox": "rystem_outbox_enqueue",
    "PostgresOutboxStatus": "rystem_outbox_status",
    "PostgresDnsWorker": "rystem_dns_worker",
    "PostgresOutboxRetention": "rystem_outbox_retention",
    "PostgresOutboxWorker": "rystem_outbox_worker",
    "PostgresDkimSigning": "rystem_signing",
    "PostgresFeedbackCorrelation": "rystem_feedback_correlation",
    "PostgresRecipientBounce": "rystem_bounce_feedback",
    "PostgresDnsProvisioning": "rystem_dns_provisioning",
}

# The roles of mail hosts and mailboxes, mapped by the Azure installation only (infra/azure/aks).
MAIL_ROLES = {
    "PostgresMx": "rystem_mx",
    "PostgresDelivery": "rystem_delivery",
    "PostgresMailAccess": "rystem_mail_access",
    "PostgresMailAuth": "rystem_mail_auth",
    "PostgresMailSubmit": "rystem_mail_submit",
    "PostgresMailMaintenance": "rystem_mail_maintenance",
    "PostgresMailUser": "rystem_mail_user",
}

# Selling through the Licensing Hub (013), mapped by the Azure installation only (infra/azure/aks).
MARKETPLACE_ROLES = {"PostgresMarketplace": "rystem_marketplace"}

# Sending webhooks to customers' applications (003), mapped by the Azure installation only (infra/azure/aks).
WEBHOOK_ROLES = {"PostgresWebhookDispatch": "rystem_webhook_dispatch"}

# Attachments of the public API (001): taking files and removing them, mapped by the Azure installation only.
ATTACHMENT_ROLES = {"PostgresEmailUpload": "rystem_email_upload", "PostgresContentRetention": "rystem_content_retention"}

def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError()
        result[key] = value
    return result

def guid(value):
    if not isinstance(value, str) or not re.fullmatch(r"[0-9a-fA-F-]{36}", value):
        raise ValueError()
    parsed = uuid.UUID(value)
    if not parsed.int or str(parsed) != value.lower():
        raise ValueError()
    return str(parsed)

def mapping(raw):
    value = json.loads(raw, object_pairs_hook=unique_object)
    if not isinstance(value, dict) or not {"Postgres","PostgresTenant"} <= value.keys() or not value.keys() <= ROLES.keys():
        raise ValueError()
    clients, principals, resources = set(), set(), set()
    result = {}
    for capability, identity in sorted(value.items()):
        if not isinstance(identity, dict) or set(identity) != {"id","name","client_id","principal_id"}:
            raise ValueError()
        client, principal = guid(identity["client_id"]), guid(identity["principal_id"])
        resource, name = identity["id"], identity["name"]
        if not isinstance(resource,str) or not isinstance(name,str):
            raise ValueError()
        match = re.fullmatch(r"/subscriptions/([0-9a-fA-F-]{36})/resourceGroups/([A-Za-z0-9._()-]{1,90})/providers/Microsoft.ManagedIdentity/userAssignedIdentities/([A-Za-z0-9_-]{1,128})",resource,re.I)
        if not match or match[3] != name or client == principal:
            raise ValueError()
        guid(match[1])
        if client in clients or principal in principals or resource.lower() in resources:
            raise ValueError()
        clients.add(client)
        principals.add(principal)
        resources.add(resource.lower())
        result[capability] = (ROLES[capability], principal, client, match[1].lower(), match[2].lower())
    if len({(v[3],v[4]) for v in result.values()}) != 1 or clients & principals:
        raise ValueError()
    return result

def generate(raw):
    entries = mapping(raw)
    lines = ["-- REVIEW ONLY: execute separately in the postgres database as the reviewed Entra administrator.",
             "-- Fresh principal creation only; existing names must be investigated, never adopted automatically.",
             "-- No schema grants, owner grants, passwords or connection attempts.",
             r"\set ON_ERROR_STOP on",
             "BEGIN;",
             "DO $$ BEGIN IF current_database() <> 'postgres' THEN RAISE EXCEPTION 'Connect to postgres database'; END IF; END $$;"]
    names = ",".join("'"+v[0]+"'" for v in entries.values())
    lines.append("DO $$ BEGIN IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname IN ("+names+")) THEN RAISE EXCEPTION 'Existing role; review manually'; END IF; END $$;")
    for capability,(role,principal,client,_,_) in entries.items():
        lines.append(f"-- {capability}")
        lines.append(f"SELECT * FROM pg_catalog.pgaadauth_create_principal_with_oid('{role}', '{principal}', 'service', false, false);")
    lines.append("COMMIT;")
    lines.append("-- Review identities and apply only the exact existing SQL grants in docs/database-runtime.md.")
    return "\n".join(lines)+"\n"

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("identity_output",type=Path)
    parser.add_argument("sql_output",type=Path)
    args=parser.parse_args()
    try:
        info=args.identity_output.lstat()
        if not stat.S_ISREG(info.st_mode) or info.st_nlink!=1 or not 0<info.st_size<=65536:
            raise ValueError()
        with args.identity_output.open("rb") as stream:
            raw=stream.read(65537)
        if len(raw)!=info.st_size:
            raise ValueError()
        script=generate(raw)
        with args.sql_output.open("x",encoding="ascii") as stream:
            stream.write(script)
    except (OSError,ValueError,TypeError,UnicodeError):
        print("Principal mapping preparation failed; review local input.",file=sys.stderr)
        return 1
    print('{"prepared":true,"reviewOnly":true}')
    return 0

if __name__=="__main__":
    sys.exit(main())
