# Octopus Cloud Host image (P0, design/cloud/01 §5)
# Build from the Octopus repository root:
#   docker build -f deploy/cloud-host/Dockerfile -t octopus-cloud-host:dev .

ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0
ARG RUNTIME_BASE_IMAGE=ubuntu:24.04

FROM ${DOTNET_SDK_IMAGE} AS build
ARG TARGETARCH
ARG APP_VERSION=1.0.0
WORKDIR /src

# NativeAOT prerequisites for Octopus.SignalForwarder (clang linker, strip/objcopy, zlib).
RUN apt-get update && apt-get install -y --no-install-recommends \
        clang \
        binutils \
        zlib1g-dev \
    && rm -rf /var/lib/apt/lists/*

# Restore dependencies first for Docker layer caching.
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig Octopus.slnx ./
COPY src/ src/

RUN --mount=type=cache,id=octopus-nuget-${TARGETARCH},target=/root/.nuget/packages \
    case "${TARGETARCH:-$(dpkg --print-architecture)}" in \
        amd64) RID="linux-x64" ;; \
        arm64) RID="linux-arm64" ;; \
        *) echo "Unsupported TARGETARCH: ${TARGETARCH}" >&2; exit 2 ;; \
    esac \
    && dotnet publish src/Octopus.Host/Octopus.Host.csproj \
        -c Release \
        -r "${RID}" \
        --self-contained true \
        -p:PublishSingleFile=false \
        -p:Version="${APP_VERSION}" \
        -o /out/host \
    && dotnet publish src/Octopus.SignalForwarder/Octopus.SignalForwarder.csproj \
        -c Release \
        -r "${RID}" \
        --self-contained true \
        -o /out/signal \
    && cp /out/signal/octopus-signal /out/host/octopus-signal

FROM ${RUNTIME_BASE_IMAGE} AS runtime
ARG DEBIAN_FRONTEND=noninteractive
ARG APP_VERSION=1.0.0
ARG BASE_IMAGE_VERSION=2026.12.14

LABEL org.octopus.base-image-version="${BASE_IMAGE_VERSION}"

# Base developer toolchain + .NET runtime libraries (libicu, libssl, zlib; octopus-host has zero Avalonia/Skia/fontconfig deps).
RUN apt-get update && apt-get install -y --no-install-recommends \
        ca-certificates \
        curl \
        git \
        build-essential \
        ripgrep \
        tmux \
        unzip \
        sudo \
        locales \
        openssh-client \
        libicu74 \
        libssl3 \
        zlib1g \
    && locale-gen en_US.UTF-8 \
    && rm -rf /var/lib/apt/lists/*

# Create the non-root octo user (uid 1000; ubuntu:24.04 ships with uid 1000 "ubuntu", rename/reuse it cleanly).
RUN if id -u ubuntu >/dev/null 2>&1; then \
        usermod -l octo -d /home/octo -m ubuntu && groupmod -n octo ubuntu; \
    else \
        useradd -m -u 1000 -s /bin/bash octo; \
    fi \
    && echo "octo ALL=(ALL) NOPASSWD:ALL" > /etc/sudoers.d/octo \
    && chmod 0440 /etc/sudoers.d/octo

# Install fnm + Node LTS, uv + latest stable Python, and coding agent CLIs into /usr/local/share/octo-tools.
# Placed before COPY --from=build so host code rebuilds reuse this toolchain layer from BuildKit cache.
# Note: in production, mounting a persistent XFS volume over /home/octo hides files baked inside /home/octo,
# so tool binaries live under /usr/local/share/octo-tools and are added to PATH.
ENV FNM_DIR=/usr/local/share/octo-tools/fnm \
    UV_INSTALL_DIR=/usr/local/bin \
    UV_PYTHON_INSTALL_DIR=/usr/local/share/octo-tools/python \
    NPM_CONFIG_PREFIX=/usr/local/share/octo-tools/npm
RUN mkdir -p "${FNM_DIR}" "${NPM_CONFIG_PREFIX}" "${UV_PYTHON_INSTALL_DIR}" \
    && curl -fsSL https://fnm.vercel.app/install | bash -s -- --install-dir /usr/local/bin --skip-shell \
    && fnm install --lts \
    && fnm default lts-latest \
    && ln -sf "$(fnm exec --using=lts-latest which node)" /usr/local/bin/node \
    && ln -sf "$(fnm exec --using=lts-latest which npm)" /usr/local/bin/npm \
    && ln -sf "$(fnm exec --using=lts-latest which npx)" /usr/local/bin/npx \
    && curl -LsSf https://astral.sh/uv/install.sh | sh \
    && uv python install \
    && PY_BIN="$(ls -d "${UV_PYTHON_INSTALL_DIR}"/cpython-3*/bin | sort -V | tail -1)" \
    && ln -sf "${PY_BIN}/python3" /usr/local/bin/python3 \
    && ln -sf "${PY_BIN}/python3" /usr/local/bin/python \
    && ln -sf "${PY_BIN}/pip3" /usr/local/bin/pip3 \
    && ln -sf "${PY_BIN}/pip3" /usr/local/bin/pip \
    && chown -R octo:octo /usr/local/share/octo-tools

# Install coding agent CLIs and ACP adapters in a dedicated layer with pinned versions
# so version bumps deterministically invalidate BuildKit cache without reinstalling Node/Python.
ARG CLAUDE_CODE_VERSION=2.1.346
ARG CODEX_VERSION=0.177.4
ARG CLAUDE_AGENT_ACP_VERSION=0.117.1
ARG CODEX_ACP_VERSION=2.14.1
RUN npm install -g \
        "@anthropic-ai/claude-code@${CLAUDE_CODE_VERSION}" \
        "@openai/codex@${CODEX_VERSION}" \
        "@agentclientprotocol/claude-agent-acp@${CLAUDE_AGENT_ACP_VERSION}" \
        "@agentclientprotocol/codex-acp@${CODEX_ACP_VERSION}" \
    && npm cache clean --force \
    && chown -R octo:octo "${NPM_CONFIG_PREFIX}"

COPY --from=build /out/host /opt/octopus-host
COPY deploy/cloud-host/octopus-supervisor.sh /usr/local/bin/octopus-supervisor
RUN printf '%s\n' "${APP_VERSION}" > /opt/octopus-host/version.txt \
    && printf '%s\n' "${BASE_IMAGE_VERSION}" > /etc/octopus-base-image-version \
    && ln -sf /opt/octopus-host/octopus-host /usr/local/bin/octopus-host \
    && chmod +x /opt/octopus-host/octopus-host /opt/octopus-host/octopus-signal /usr/local/bin/octopus-supervisor \
    && mkdir -p /var/lib/octopus/runtime/releases /var/lib/octopus/runtime/staging \
    && chown -R octo:octo /var/lib/octopus \
    && chmod 0700 /var/lib/octopus

ENV HOME=/home/octo \
    LANG=en_US.UTF-8 \
    LC_ALL=en_US.UTF-8 \
    OCTOPUS_DATA_DIR=/home/octo/.octopus \
    OCTOPUS_STATE_DIR=/var/lib/octopus \
    OCTOPUS_RUNTIME_DIR=/var/lib/octopus/runtime \
    PATH="/usr/local/share/octo-tools/npm/bin:/home/octo/.local/bin:/home/octo/.local/share/fnm/aliases/default/bin:${PATH}"

USER octo
WORKDIR /home/octo
VOLUME ["/home/octo"]

ENTRYPOINT ["/usr/local/bin/octopus-supervisor"]
