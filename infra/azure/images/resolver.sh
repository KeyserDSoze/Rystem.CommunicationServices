#!/bin/sh
# The trust anchor is updated in place (RFC 5011), so it needs a writable copy.
set -eu
cp /usr/share/dnssec-root/trusted-key.key /tmp/root.key
exec unbound -d -c /etc/unbound/rystem.conf
