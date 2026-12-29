# ==============================================================================
# Multi-Stage Dockerfile: ControlPlane Frontend (React 19 + Nginx)
# ==============================================================================

# Stage 1: Compile Vite & React 19 Assets
FROM --platform=$BUILDPLATFORM node:22-alpine AS build
WORKDIR /app

# Install dependencies using lockfile
COPY src/frontend/package.json src/frontend/package-lock.json ./
RUN npm ci

# Copy frontend source files and run production build
COPY src/frontend/ ./
RUN npm run build

# Stage 2: Unprivileged Nginx Runtime
FROM nginxinc/nginx-unprivileged:alpine AS runtime

# Temporarily elevate to create a dedicated high UID/GID (> 10000) runtime
# user matching charts/controlplane/values.yaml (KSV-0020 / KSV-0021).
# /var/log/nginx is chowned non-recursively: access.log and error.log are
# symlinks to /dev/stdout and /dev/stderr that must stay untouched.
USER root
RUN addgroup -g 10002 -S controlplane && \
    adduser -D -S -u 10002 -G controlplane -h /tmp -s /sbin/nologin controlplane && \
    chown -R 10002:10002 /etc/nginx /var/cache/nginx && \
    chown 10002:10002 /var/log/nginx

# Copy custom Nginx configuration with reverse proxy & WebSocket support
COPY --chown=10002:10002 docker/frontend/nginx.conf /etc/nginx/nginx.conf
COPY docker/frontend/40-configure-csp.sh /docker-entrypoint.d/40-configure-csp.sh

# Copy compiled static distribution into Nginx document root
COPY --from=build /app/dist /usr/share/nginx/html

# Explicitly declare the non-root high UID/GID runtime user (> 10000).
# Numeric IDs satisfy image scanners and Kubernetes runAsNonRoot checks.
USER 10002:10002

EXPOSE 8080

# Health check probe against local Nginx endpoint
HEALTHCHECK --interval=15s --timeout=3s --start-period=5s --retries=3 \
    CMD wget -q --spider http://127.0.0.1:8080/ || exit 1

CMD ["nginx", "-g", "daemon off;"]
