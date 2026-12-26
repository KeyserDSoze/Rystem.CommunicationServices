# Virus scanner of the mail server; the official image keeps its signatures up to date itself.
ARG CLAMAV_IMAGE=clamav/clamav:1.5@sha256:46eb6eaa5c37f92e472b9347090a5bb09f6d2ed57a0fce36af0843ddea98eddd

FROM ${CLAMAV_IMAGE}
# Limits the platform relies on (docs/mailboxes.md): without AlertExceedsMax a file too large to inspect passes.
ENV CLAMD_CONF_StreamMaxLength=80M CLAMD_CONF_MaxFileSize=80M CLAMD_CONF_MaxScanSize=200M CLAMD_CONF_AlertExceedsMax=yes
