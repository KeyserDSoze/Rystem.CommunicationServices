# Judges outgoing mail for spam and abuse (specification 015, ADR 0280): upstream rspamd with our settings, which
# keep it to the content of a message. Build from deploy/rspamd:
#   docker build -f infra/azure/images/rspamd.Dockerfile -t rystem-rspamd deploy/rspamd
ARG RSPAMD_IMAGE=rspamd/rspamd:4.3@sha256:54e7e8355c077345fccc12ddf0175bba4c73fe6dd7ac6aaaa22b44d12edad806

FROM ${RSPAMD_IMAGE}
USER 0
COPY local.d/ /etc/rspamd/local.d/
COPY lua.local.d/ /etc/rspamd/lua.local.d/
COPY rspamd.conf.local.override /etc/rspamd/
COPY disabled-modules /tmp/disabled-modules
RUN set -eu; \
    for module in $(grep -v '^#' /tmp/disabled-modules); do \
      printf 'enabled = false;\n' > "/etc/rspamd/local.d/$module.conf"; \
    done; \
    rm /tmp/disabled-modules; chmod -R a+rX /etc/rspamd
USER 11333
# No maps are fetched from the internet.
ENV RSPAMD_MAPS_MIRROR=file:///nonexistent
# The image asks its controller, which is off here.
HEALTHCHECK --interval=30s --timeout=5s --start-period=30s \
  CMD bash -c 'exec 3<>/dev/tcp/127.0.0.1/11333; printf "GET /ping HTTP/1.0\r\n\r\n" >&3; grep -q pong <&3'
