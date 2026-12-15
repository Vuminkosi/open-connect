# OpenConnect Outbox relay host: publishes committed outbox entries to JetStream.
# Build context is the repository root.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /repo
COPY Directory.Build.props Directory.Packages.props global.json ./
COPY build/supported-frameworks.props build/supported-frameworks.props
COPY src/OpenConnect.Abstractions/ src/OpenConnect.Abstractions/
COPY src/OpenConnect.Core/ src/OpenConnect.Core/
COPY src/OpenConnect.Metering/ src/OpenConnect.Metering/
COPY src/OpenConnect.Persistence.EFCore/ src/OpenConnect.Persistence.EFCore/
COPY src/OpenConnect.Transport.Nats/ src/OpenConnect.Transport.Nats/
COPY src/OpenConnect.WorkerHosts.Outbox/ src/OpenConnect.WorkerHosts.Outbox/
COPY site/OpenConnect.Docs/Cloud/PostgresSecretConfiguration.cs site/OpenConnect.Docs/Cloud/NatsSecretConfiguration.cs site/OpenConnect.Docs/Cloud/
RUN dotnet restore src/OpenConnect.WorkerHosts.Outbox/OpenConnect.WorkerHosts.Outbox.csproj --locked-mode \
    && dotnet publish src/OpenConnect.WorkerHosts.Outbox/OpenConnect.WorkerHosts.Outbox.csproj \
    -c Release --no-restore -o /app/publish /p:ContinuousIntegrationBuild=true

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /app/publish ./
# Non-root execution. No model volume is mounted: this host only relays envelopes.
USER app
ENTRYPOINT ["dotnet", "OpenConnect.WorkerHosts.Outbox.dll"]
