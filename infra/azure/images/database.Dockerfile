# Context staged by tools/azure/install.py: database.sh only.
ARG POSTGRES_IMAGE=postgres:17-alpine

FROM ${POSTGRES_IMAGE}
COPY database.sh /database.sh
USER postgres
ENTRYPOINT ["/bin/sh", "/database.sh"]
