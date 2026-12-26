# Virus scanner of the mail server. It runs as the clamav user (UID 100) on a read-only root, so its settings are
# written here; signatures live on a volume and /tmp holds the local socket.
ARG CLAMAV_IMAGE=clamav/clamav:1.5@sha256:46eb6eaa5c37f92e472b9347090a5bb09f6d2ed57a0fce36af0843ddea98eddd

FROM ${CLAMAV_IMAGE}
# Limits the platform relies on (docs/mailboxes.md): without AlertExceedsMax a file too large to inspect passes.
# Reloading signatures in parallel would double the memory, so scans wait during a reload instead.
RUN set -eu; \
    sed -i -E '/^(LogFile|LogTime|UpdateLogFile|User|DatabaseOwner|StreamMaxLength|MaxFileSize|MaxScanSize|AlertExceedsMax|ConcurrentDatabaseReload)[[:space:]]/d' \
      /etc/clamav/clamd.conf /etc/clamav/freshclam.conf; \
    printf '%s\n' 'StreamMaxLength 80M' 'MaxFileSize 80M' 'MaxScanSize 200M' 'AlertExceedsMax yes' \
      'ConcurrentDatabaseReload no' >> /etc/clamav/clamd.conf
USER 100
