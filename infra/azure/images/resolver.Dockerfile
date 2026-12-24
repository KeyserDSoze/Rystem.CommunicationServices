# DNSSEC-validating resolver for the application in the same replica; reachable on loopback only.
ARG ALPINE_IMAGE=alpine:3.22

FROM ${ALPINE_IMAGE}
RUN apk add --no-cache unbound dnssec-root
COPY unbound.conf /etc/unbound/rystem.conf
COPY resolver.sh /resolver.sh
USER unbound
ENTRYPOINT ["/bin/sh", "/resolver.sh"]
