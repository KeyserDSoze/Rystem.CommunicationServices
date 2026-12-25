# syntax=docker/dockerfile:1
# Override with reviewed digest-pinned images for a release.
ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0
ARG DOTNET_ASPNET_IMAGE=mcr.microsoft.com/dotnet/aspnet:11.0
FROM ${DOTNET_SDK_IMAGE} AS publish
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY src/backend/ src/backend/
# true only for the local end-to-end stack (deploy/compose.e2e.yml): compiles in the simulated DNS provider.
ARG SIMULATED_PROVIDERS=false
RUN dotnet publish src/backend/Applications/Applications.csproj -c Release --no-self-contained -o /publish/application -p:RystemSimulatedProviders=$SIMULATED_PROVIDERS
RUN dotnet publish src/backend/DsnCollector/DsnCollector.csproj -c Release --no-self-contained -o /publish/collector
RUN dotnet publish src/backend/PostfixLedgerAdmin/PostfixLedgerAdmin.csproj -c Release --no-self-contained -o /publish/ledger-admin
RUN dotnet publish src/backend/MailHost/MailHost.csproj -c Release --no-self-contained -o /publish/mailhost

FROM ${DOTNET_ASPNET_IMAGE} AS application
WORKDIR /app
COPY --from=publish /publish/application/ ./
ENV ASPNETCORE_HTTP_PORTS=8080 DOTNET_EnableDiagnostics=0
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet","Applications.dll"]

# Infrastructures uses Microsoft.AspNetCore.App; use the ASP.NET runtime here too.
FROM ${DOTNET_ASPNET_IMAGE} AS collector
WORKDIR /app
COPY --from=publish /publish/collector/ /app/collector/
COPY --from=publish /publish/ledger-admin/ /app/ledger-admin/
ENV DOTNET_EnableDiagnostics=0
USER $APP_UID
ENTRYPOINT ["/app/collector/DsnCollector"]

# The mail host of direct delivery: the delivery role (deploy/compose.delivery.yml) or the bounce listener
# (deploy/compose.mx.yml, MailHost__Role=mx).
FROM ${DOTNET_ASPNET_IMAGE} AS mailhost
WORKDIR /app
COPY --from=publish /publish/mailhost/ ./
ENV ASPNETCORE_HTTP_PORTS=8080 DOTNET_EnableDiagnostics=0
USER $APP_UID
ENTRYPOINT ["dotnet","MailHost.dll"]
