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
FROM nginxinc/nginx-unprivileged:1.27-alpine@sha256:65e3e85dbaed8ba248841d9d58a899b6197106c23cb0ff1a132b7bfe0547e4c0 AS runtime

COPY --from=build /app/dist/tunisia-einvoicing-web/browser /usr/share/nginx/html
COPY nginx/security-headers.inc /etc/nginx/conf.d/security-headers.inc
COPY nginx/default.conf /etc/nginx/conf.d/default.conf

USER 101

EXPOSE 8080

HEALTHCHECK --interval=10s --timeout=3s --start-period=5s --retries=3 \
    CMD ["wget", "-q", "-O", "/dev/null", "http://127.0.0.1:8080/healthz"]
