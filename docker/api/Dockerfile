# ==============================================================================
# Multi-Stage Dockerfile: ControlPlane.Api (.NET 10 Web API)
# ==============================================================================

# Stage 1: Build & Publish API (.NET 10)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source

# Cache project restore layers
COPY src/Aspire/ControlPlane.ServiceDefaults/ControlPlane.ServiceDefaults.csproj src/Aspire/ControlPlane.ServiceDefaults/
COPY src/ControlPlane.Api/ControlPlane.Api.csproj src/ControlPlane.Api/
RUN dotnet restore src/ControlPlane.Api/ControlPlane.Api.csproj

# Copy project source trees
COPY src/Aspire/ControlPlane.ServiceDefaults/ src/Aspire/ControlPlane.ServiceDefaults/
COPY src/ControlPlane.Api/ src/ControlPlane.Api/

# Compile and publish optimized Release build
RUN dotnet publish src/ControlPlane.Api/ControlPlane.Api.csproj \
    -c Release \
    -o /app/publish \
    --no-restore && \
    rm -rf /app/publish/runtimes/osx* /app/publish/runtimes/win* && \
    find /app/publish -name "*.pdb" -delete

# Stage 2: Hardened Production Runtime
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# Supply-chain pin: Trivy must stay on an explicit known-good version.
# Never use the floating `latest` tag, and never v0.69.4 (CVE-2026-33634).
# The binary is fetched from the official GitHub release tarball and its
# SHA-256 checksum is verified before installation (instead of piping a
# remote install.sh into sh).
ARG TRIVY_VERSION=0.77.0

# Install minimal curl, ca-certificates, helm CLI, ipmitool, and the trivy CLI
# (container image vulnerability scanning), then purge apt cache
RUN apt-get update && \
    apt-get install -y --no-install-recommends curl ca-certificates ipmitool && \
    curl -fsSL https://raw.githubusercontent.com/helm/helm/main/scripts/get-helm-3 | bash && \
    case "$(uname -m)" in \
        x86_64) TRIVY_ARCH=64bit ;; \
        aarch64|arm64) TRIVY_ARCH=ARM64 ;; \
        armv7l) TRIVY_ARCH=ARM ;; \
        s390x) TRIVY_ARCH=s390x ;; \
        ppc64le) TRIVY_ARCH=ppc64le ;; \
        riscv64) TRIVY_ARCH=riscv64 ;; \
        *) echo "unsupported architecture: $(uname -m)" && exit 1 ;; \
    esac && \
    curl -fsSLo /tmp/trivy.tar.gz \
        "https://github.com/aquasecurity/trivy/releases/download/v${TRIVY_VERSION}/trivy_${TRIVY_VERSION}_Linux-${TRIVY_ARCH}.tar.gz" && \
    curl -fsSLo /tmp/trivy-checksums.txt \
        "https://github.com/aquasecurity/trivy/releases/download/v${TRIVY_VERSION}/trivy_${TRIVY_VERSION}_checksums.txt" && \
    expected_checksum=$(grep " trivy_${TRIVY_VERSION}_Linux-${TRIVY_ARCH}.tar.gz\$" /tmp/trivy-checksums.txt | awk '{print $1}') && \
    actual_checksum=$(sha256sum /tmp/trivy.tar.gz | awk '{print $1}') && \
    [ -n "$expected_checksum" ] && [ "$expected_checksum" = "$actual_checksum" ] && \
    tar -xzf /tmp/trivy.tar.gz -C /tmp trivy && \
    install -m 0755 /tmp/trivy /usr/local/bin/trivy && \
    rm -f /tmp/trivy.tar.gz /tmp/trivy-checksums.txt /tmp/trivy && \
    trivy --version && \
    rm -rf /var/lib/apt/lists/*

# Copy published binaries from build stage
COPY --from=build /app/publish .
COPY src/agent/scripts/ /app/scripts/

# Create dedicated unprivileged user/group (UID/GID 10001 > 10000) matching
# charts/controlplane/values.yaml (KSV-0020 / KSV-0021) to avoid collisions
# with host user tables, then create writable agent distribution directory for
# dynamic binary downloads, the trivy vulnerability database cache (override
# via TRIVY_CACHE_DIR), and the syft companion-binary cache (override via
# SYFT_CACHE_DIR). The syft cache lives on its own volume: 3 pinned syft
# binaries (~60-90 MB each) cannot share the size-limited agent-dist emptyDir.
RUN groupadd --gid 10001 controlplane && \
    useradd --uid 10001 --gid 10001 --create-home --home-dir /home/controlplane \
        --shell /usr/sbin/nologin controlplane && \
    mkdir -p /app/agent-dist /app/trivy-cache /app/syft-cache && \
    chown -R 10001:10001 /app/agent-dist /app/trivy-cache /app/syft-cache

ENV TRIVY_CACHE_DIR=/app/trivy-cache \
    SYFT_CACHE_DIR=/app/syft-cache

# Enforce execution under unprivileged non-root user (controlplane, UID/GID
# 10001 > 10000). Numeric IDs let image scanners and Kubernetes
# runAsNonRoot checks verify the identity directly without parsing /etc/passwd.
USER 10001:10001

EXPOSE 8080
ENV ASPNETCORE_HTTP_PORTS=8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_EnableDiagnostics=0

# Periodic health check probe against /healthz
HEALTHCHECK --interval=15s --timeout=3s --start-period=10s --retries=3 \
    CMD curl -f http://localhost:8080/healthz || exit 1

ENTRYPOINT ["dotnet", "ControlPlane.Api.dll"]
