# Context staged by tools/azure/install.py: frontend/ (the portal sources) and edge.sh.
ARG NODE_IMAGE=node:22-alpine
ARG NGINX_IMAGE=nginx:stable-alpine

FROM ${NODE_IMAGE} AS build
WORKDIR /app
COPY frontend/ ./
RUN npm install --no-audit --no-fund --no-package-lock && CI=1 npm run build && rm -f dist/metadata.json

FROM ${NGINX_IMAGE}
COPY --from=build /app/dist/ /portal/
COPY edge.sh /edge.sh
USER 101
ENTRYPOINT ["/bin/sh", "/edge.sh"]
