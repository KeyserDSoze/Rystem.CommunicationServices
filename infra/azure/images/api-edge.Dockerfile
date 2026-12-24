# Context staged by tools/azure/install.py: edge.sh only.
ARG NGINX_IMAGE=nginx:stable-alpine

FROM ${NGINX_IMAGE}
COPY edge.sh /edge.sh
USER 101
ENTRYPOINT ["/bin/sh", "/edge.sh"]
