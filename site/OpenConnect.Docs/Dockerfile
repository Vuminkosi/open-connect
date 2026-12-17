FROM busybox:1.36.1-musl@sha256:3c6ae8008e2c2eedd141725c30b20d9c36b026eb796688f88205845ef17aa213 AS health-tools

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /repo
COPY Directory.Build.props Directory.Packages.props global.json dotnet-tools.json docfx.json ./
COPY build/supported-frameworks.props build/supported-frameworks.props
COPY src/ src/
COPY site/OpenConnect.Docs/ site/OpenConnect.Docs/
COPY site/OpenConnect.Docs.AssistantHost/ site/OpenConnect.Docs.AssistantHost/
RUN dotnet tool restore --tool-manifest dotnet-tools.json \
    && for project in src/*/*.csproj; do \
        case "$project" in src/OpenConnect.WorkerHosts.*/*|src/OpenConnect.LiveUI.Compiler/*) continue ;; esac; \
        dotnet restore "$project" --locked-mode || exit 1; \
    done \
    && dotnet tool run docfx metadata docfx.json \
    && test -s site/OpenConnect.Docs/generated/api/v1/OpenConnect.Abstractions.AgentId.yml \
    && dotnet restore site/OpenConnect.Docs/OpenConnect.Docs.csproj --locked-mode \
    && dotnet publish site/OpenConnect.Docs/OpenConnect.Docs.csproj -c Release --no-restore -o /out \
    && test -s /out/generated/api/v1/OpenConnect.Abstractions.AgentId.yml \
    && dotnet restore site/OpenConnect.Docs.AssistantHost/OpenConnect.Docs.AssistantHost.csproj --locked-mode \
    && dotnet publish site/OpenConnect.Docs.AssistantHost/OpenConnect.Docs.AssistantHost.csproj -c Release --no-restore -o /out-assistant

FROM python:3.12-slim AS gateway-python-dependencies
COPY --from=ghcr.io/astral-sh/uv:0.13.6 /uv /uvx /bin/
ENV UV_COMPILE_BYTECODE=1 UV_LINK_MODE=copy CMAKE_BUILD_PARALLEL_LEVEL=2 CMAKE_ARGS="-DGGML_NATIVE=OFF -DGGML_OPENMP=ON"
RUN apt-get update && apt-get install -y --no-install-recommends build-essential cmake \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app/workers/inference
COPY workers/common/pyproject.toml /app/workers/common/pyproject.toml
COPY workers/common/src/ /app/workers/common/src/
COPY workers/inference/pyproject.toml workers/inference/uv.lock ./
RUN uv sync --locked --no-dev --extra cloud-inference --no-install-project

FROM node:24-bookworm-slim AS node

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble@sha256:aac50ceef10391e78a899e3d2ccd00bbafa2dcb56ccf4586cbccf00edb84fc21 AS runtime
RUN sed -i 's|http://archive.ubuntu.com/ubuntu/|https://azure.archive.ubuntu.com/ubuntu/|g; s|http://security.ubuntu.com/ubuntu/|https://azure.archive.ubuntu.com/ubuntu/|g' /etc/apt/sources.list.d/ubuntu.sources \
    && apt-get update --error-on=any -o Acquire::Retries=3 -o Acquire::https::Timeout=15 \
    && apt-get install -y --no-install-recommends curl libgomp1 openssl 'certbot=2.9.0-1*' -o Acquire::Retries=3 -o Acquire::https::Timeout=15 \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /home/app/.aspnet/DataProtection-Keys \
    && chown -R app:app /home/app/.aspnet
COPY --from=node /usr/local/bin/node /usr/local/bin/node
COPY --from=gateway-python-dependencies /usr/local/bin/python3.12 /usr/local/bin/python3 /usr/local/bin/python /usr/local/bin/
COPY --from=gateway-python-dependencies /usr/local/lib/libpython3.12* /usr/local/lib/
COPY --from=gateway-python-dependencies /usr/local/lib/python3.12 /usr/local/lib/python3.12
RUN ldconfig
COPY --from=gateway-python-dependencies /app/workers/inference/.venv /app/workers/inference/.venv
COPY --chown=app:app workers/inference/src/openconnect_inference/__init__.py \
    workers/inference/src/openconnect_inference/cloud_consumption.py \
    workers/inference/src/openconnect_inference/cloud_execution.py \
    workers/inference/src/openconnect_inference/cloud_llama_runtime.py \
    workers/inference/src/openconnect_inference/cloud_quote.py \
    /app/workers/inference/src/openconnect_inference/
WORKDIR /app
COPY --from=build --chown=app:app /out/ ./
COPY --from=build --chown=app:app /out-assistant/ /app/assistant/
COPY --chown=app:app cloud/gateway/*.mjs /app/gateway/
COPY scripts/beta/bootstrap_state.py /app/bootstrap/bootstrap_state.py
COPY scripts/beta/bootstrap_outbox.py /app/bootstrap/bootstrap_outbox.py
COPY scripts/beta/bootstrap_public_certificate.py /app/bootstrap/bootstrap_public_certificate.py
COPY scripts/beta/bootstrap_acme.py scripts/beta/acme-renew.sh /app/bootstrap/
COPY scripts/beta/bootstrap_deployment_bindings.py /app/bootstrap/bootstrap_deployment_bindings.py
COPY scripts/beta/bootstrap_meta_token.py /app/bootstrap/bootstrap_meta_token.py
COPY scripts/beta/bootstrap_postgres.py /app/bootstrap/bootstrap_postgres.py
COPY scripts/beta/bootstrap_nats.py /app/bootstrap/bootstrap_nats.py
COPY scripts/beta/bootstrap_minio_root.py /app/bootstrap/bootstrap_minio_root.py
COPY scripts/beta/bootstrap_minio_app.py /app/bootstrap/bootstrap_minio_app.py
COPY scripts/beta/bootstrap_worker_secrets.py /app/bootstrap/bootstrap_worker_secrets.py
COPY scripts/beta/bootstrap_cloud_secrets.py /app/bootstrap/bootstrap_cloud_secrets.py
COPY scripts/beta/bootstrap_app_identity.py /app/bootstrap/bootstrap_app_identity.py
COPY scripts/beta/bootstrap_meta_key.py /app/bootstrap/bootstrap_meta_key.py
COPY scripts/beta/bootstrap_pki.py /app/bootstrap/bootstrap_pki.py
COPY scripts/beta/bootstrap_pki_exports.py /app/bootstrap/bootstrap_pki_exports.py
COPY scripts/beta/bootstrap_pki_orchestrator.py /app/bootstrap/bootstrap_pki_orchestrator.py
COPY scripts/beta/meta_defaults.py /app/bootstrap/meta_defaults.py
COPY scripts/beta/bootstrap_catalog_manifest.py /app/bootstrap/bootstrap_catalog_manifest.py
COPY scripts/beta/bootstrap_assets.py /app/bootstrap/bootstrap_assets.py
COPY --from=health-tools /bin/busybox /app/bootstrap/bin/busybox
COPY scripts/beta/bootstrap.sh scripts/beta/edge-entrypoint.sh scripts/beta/provision_clamav.py scripts/beta/worker_secrets_exec.py scripts/beta/freshclam-entrypoint.sh scripts/beta/edge-acme-entrypoint.sh /app/bootstrap/scripts/
COPY infra/beta/edge.conf infra/beta/edge-production.conf infra/beta/acme-http.conf infra/beta/waf.conf infra/beta/waf-crs-exclusions.conf infra/beta/worker-tls.conf infra/beta/worker-tls-production.conf infra/beta/nats.conf infra/beta/nats-entrypoint.sh infra/beta/otel-collector.yaml infra/beta/meta-provider-contract.json /app/bootstrap/infra/
COPY workers/document-intelligence/config/clamd.conf workers/document-intelligence/config/beta.json /app/bootstrap/document/
COPY --chown=app:app site/OpenConnect.Docs/entrypoint.sh /app/entrypoint.sh
RUN chmod +x /app/entrypoint.sh
USER app
ENV ASPNETCORE_URLS=http://+:8080 \
    NODE_ENV=production \
    CLOUD_GATEWAY_ENABLED=true \
    CLOUD_GATEWAY_PORT=8091 \
    PYTHONDONTWRITEBYTECODE=1 \
    HF_HUB_OFFLINE=1 \
    TRANSFORMERS_OFFLINE=1
EXPOSE 8080 8091
ENTRYPOINT ["/app/entrypoint.sh"]
