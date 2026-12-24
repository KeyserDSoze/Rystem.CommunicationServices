#!/bin/sh
# Writes the configuration rendered by Terraform and the backend authority, then runs NGINX unprivileged.
set -eu
printf '%s\n' "${NGINX_CONF:?}" > /tmp/nginx.conf
printf '%s\n' "${UPSTREAM_CA_PEM:?}" > /tmp/upstream-ca.crt
exec nginx -e stderr -c /tmp/nginx.conf -g 'daemon off;'
