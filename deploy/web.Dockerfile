# STYRIMP web image (Next.js standalone server). Build context: repository root.
FROM node:24-slim@sha256:57701ab7c5e907b8a28c043c4ae5dad66156fc2016bc05602f07d688cf2c0202 AS deps
WORKDIR /app
COPY platform-frontend/package.json platform-frontend/package-lock.json ./
RUN npm ci --no-audit --no-fund

FROM node:24-slim@sha256:57701ab7c5e907b8a28c043c4ae5dad66156fc2016bc05602f07d688cf2c0202 AS build
WORKDIR /app
COPY --from=deps /app/node_modules ./node_modules
COPY platform-frontend/ VERSION LICENSE THIRD-PARTY-NOTICES.md ./
# lib/auth.ts validates these at module load; real values are supplied at runtime.
ENV NEXT_TELEMETRY_DISABLED=1 \
    AZURE_AD_TENANT_ID=build-placeholder \
    AZURE_AD_CLIENT_ID=build-placeholder \
    AZURE_AD_CLIENT_SECRET=build-placeholder
# Only for a build without a release tag: the public commit it was built from.
ARG STYRIMP_REVISION=""
RUN STYRIMP_REVISION="$STYRIMP_REVISION" npm run build

FROM node:24-slim@sha256:57701ab7c5e907b8a28c043c4ae5dad66156fc2016bc05602f07d688cf2c0202
WORKDIR /app
RUN groupadd -g 1400 styrimp-secrets && usermod -aG styrimp-secrets node
ENV NODE_ENV=production \
    NEXT_TELEMETRY_DISABLED=1 \
    PORT=3000 \
    HOSTNAME=0.0.0.0
COPY --from=build --chown=node:node /app/.next/standalone ./
COPY --from=build --chown=node:node /app/.next/static ./.next/static
COPY --from=build --chown=node:node /app/public ./public
COPY LICENSE THIRD-PARTY-NOTICES.md platform-frontend/app/fonts/LICENSE.txt ./
USER node
EXPOSE 3000
# A partner and a customer session cookie can meet in one request while a browser changes sides.
CMD ["node", "--max-http-header-size=24576", "server.js"]
