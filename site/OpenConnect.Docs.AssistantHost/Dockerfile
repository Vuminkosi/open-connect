FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /repo
COPY Directory.Build.props Directory.Packages.props global.json ./
COPY build/supported-frameworks.props build/supported-frameworks.props
COPY src/ src/
COPY site/OpenConnect.Docs/Services/DocumentationGatewayVisitorTokens.cs site/OpenConnect.Docs/Services/DocumentationGatewayVisitorTokens.cs
COPY site/OpenConnect.Docs/Cloud/Identity/CloudForwardedHeaders.cs site/OpenConnect.Docs/Cloud/Identity/CloudForwardedHeaders.cs
COPY site/OpenConnect.Docs/Cloud/Identity/ApplicationGrantToken.cs site/OpenConnect.Docs/Cloud/Identity/ApplicationGrantToken.cs
COPY site/OpenConnect.Docs/Cloud/GeneratedBootstrapConfiguration.cs site/OpenConnect.Docs/Cloud/GeneratedBootstrapConfiguration.cs
COPY site/OpenConnect.Docs/Cloud/PostgresSecretConfiguration.cs site/OpenConnect.Docs/Cloud/PostgresSecretConfiguration.cs
COPY site/OpenConnect.Docs/Cloud/NatsSecretConfiguration.cs site/OpenConnect.Docs/Cloud/NatsSecretConfiguration.cs
COPY site/OpenConnect.Docs/Cloud/MinioSecretConfiguration.cs site/OpenConnect.Docs/Cloud/MinioSecretConfiguration.cs
COPY site/OpenConnect.Docs/Cloud/WorkerSecretConfiguration.cs site/OpenConnect.Docs/Cloud/WorkerSecretConfiguration.cs
COPY site/OpenConnect.Docs/Cloud/Privacy/SecurityWorkerMtlsTransport.cs site/OpenConnect.Docs/Cloud/Privacy/SecurityWorkerMtlsTransport.cs
COPY site/OpenConnect.Docs/Content/ site/OpenConnect.Docs/Content/
COPY site/OpenConnect.Docs.AssistantHost/ site/OpenConnect.Docs.AssistantHost/
RUN dotnet restore site/OpenConnect.Docs.AssistantHost/OpenConnect.Docs.AssistantHost.csproj --locked-mode \
    && dotnet publish site/OpenConnect.Docs.AssistantHost/OpenConnect.Docs.AssistantHost.csproj -c Release --no-restore -o /out \
    && test -s /out/Content/v1/getting-started.md

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble@sha256:aac50ceef10391e78a899e3d2ccd00bbafa2dcb56ccf4586cbccf00edb84fc21
RUN sed -i 's|http://archive.ubuntu.com/ubuntu/|https://azure.archive.ubuntu.com/ubuntu/|g; s|http://security.ubuntu.com/ubuntu/|https://azure.archive.ubuntu.com/ubuntu/|g' /etc/apt/sources.list.d/ubuntu.sources \
    && apt-get update --error-on=any -o Acquire::Retries=3 -o Acquire::https::Timeout=15 \
    && apt-get install -y --no-install-recommends curl -o Acquire::Retries=3 -o Acquire::https::Timeout=15 \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /home/app/.aspnet/DataProtection-Keys \
    && chown -R app:app /home/app/.aspnet
WORKDIR /app
COPY --from=build --chown=app:app /out/ ./
USER app
ENTRYPOINT ["dotnet", "OpenConnect.Docs.AssistantHost.dll"]
