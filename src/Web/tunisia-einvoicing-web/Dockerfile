# ==========================================
# Stage 1: Build Angular Production Bundle
# ==========================================
FROM node:26-bookworm-slim@sha256:91800df00693b328158b9ed5ed77eb28d63afdba500fed37789eed57dc17e214 AS build
WORKDIR /app

COPY package.json package-lock.json ./
RUN npm ci

COPY angular.json tsconfig.json tsconfig.app.json ./
COPY public ./public
COPY scripts ./scripts
COPY openapi ./openapi
COPY src ./src

# Fail container build on OpenAPI drift, generator failures, or any inline <script> tag in index.html
RUN npm run api:types:check \
    && npm run test:codegen \
    && npm run build \
    && node -e "const fs=require('fs');const html=fs.readFileSync('/app/dist/tunisia-einvoicing-web/browser/index.html','utf8');if(/<script\b(?![^>]*\bsrc=)[^>]*>/i.test(html)){throw new Error('CSP violation: inline <script> detected in built index.html');}"

# ==========================================
# Stage 2: Unprivileged Nginx Runtime
# ==========================================
FROM nginx/nginx-unprivileged:1.31-alpine@sha256:49e1d0154e09907c0042c8ac6c48b760c3f1a36d0859bbe29be7738134d794b8 AS runtime

# The latest published nginx/nginx-unprivileged:1.30-alpine (and 1.31-alpine) base image still bundles
# Alpine 3.24.4 busybox/busybox-binsh/ssl_client 1.37.0-r31, which carries fixable HIGH CVEs
# (CVE-2026-140044, CVE-2026-38754, CVE-2026-124747; fixed in 1.37.0-r32/-r33/-r35).
# Upgrading OS packages here resolves those findings while keeping the pinned base digest and non-root
# USER 101 runtime. Trade-off: apk upgrade makes image rebuilds time-dependent on the Alpine mirror.
USER root
RUN apk upgrade --no-cache
USER 101

COPY --from=build /app/dist/tunisia-einvoicing-web/browser /usr/share/nginx/html
COPY nginx/security-headers.inc /etc/nginx/conf.d/security-headers.inc
COPY nginx/default.conf /etc/nginx/conf.d/default.conf

EXPOSE 8080

HEALTHCHECK --interval=10s --timeout=3s --start-period=5s --retries=3 \
    CMD ["wget", "-q", "-O", "/dev/null", "http://127.0.0.1:8080/healthz"]
