# ==========================================
# Stage 1: Build & Publish
# ==========================================
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e AS build
WORKDIR /src

# Copy solution and build configuration files first for efficient caching
COPY Directory.Build.props Directory.Packages.props global.json TunisiaEInvoicing.sln ./
COPY src/Common/TunisiaEInvoicing.Infrastructure.Shared/*.csproj src/Common/TunisiaEInvoicing.Infrastructure.Shared/
COPY src/Modules/Invoicing/TunisiaEInvoicing.Modules.Invoicing.Contracts/*.csproj src/Modules/Invoicing/TunisiaEInvoicing.Modules.Invoicing.Contracts/
COPY src/Modules/Invoicing/TunisiaEInvoicing.Modules.Invoicing/*.csproj src/Modules/Invoicing/TunisiaEInvoicing.Modules.Invoicing/
COPY src/Modules/Taxation/TunisiaEInvoicing.Modules.Taxation.Contracts/*.csproj src/Modules/Taxation/TunisiaEInvoicing.Modules.Taxation.Contracts/
COPY src/Modules/Taxation/TunisiaEInvoicing.Modules.Taxation/*.csproj src/Modules/Taxation/TunisiaEInvoicing.Modules.Taxation/
COPY src/Modules/Compliance.Teif/TunisiaEInvoicing.Modules.Compliance.Teif.Contracts/*.csproj src/Modules/Compliance.Teif/TunisiaEInvoicing.Modules.Compliance.Teif.Contracts/
COPY src/Modules/Compliance.Teif/TunisiaEInvoicing.Modules.Compliance.Teif/*.csproj src/Modules/Compliance.Teif/TunisiaEInvoicing.Modules.Compliance.Teif/
COPY src/Modules/Submission/TunisiaEInvoicing.Modules.Submission.Contracts/*.csproj src/Modules/Submission/TunisiaEInvoicing.Modules.Submission.Contracts/
COPY src/Modules/Submission/TunisiaEInvoicing.Modules.Submission/*.csproj src/Modules/Submission/TunisiaEInvoicing.Modules.Submission/
COPY src/Modules/Documents/TunisiaEInvoicing.Modules.Documents.Contracts/*.csproj src/Modules/Documents/TunisiaEInvoicing.Modules.Documents.Contracts/
COPY src/Modules/Documents/TunisiaEInvoicing.Modules.Documents/*.csproj src/Modules/Documents/TunisiaEInvoicing.Modules.Documents/
COPY src/Modules/Audit/TunisiaEInvoicing.Modules.Audit.Contracts/*.csproj src/Modules/Audit/TunisiaEInvoicing.Modules.Audit.Contracts/
COPY src/Modules/Audit/TunisiaEInvoicing.Modules.Audit/*.csproj src/Modules/Audit/TunisiaEInvoicing.Modules.Audit/
COPY src/Modules/Identity/TunisiaEInvoicing.Modules.Identity.Contracts/*.csproj src/Modules/Identity/TunisiaEInvoicing.Modules.Identity.Contracts/
COPY src/Modules/Identity/TunisiaEInvoicing.Modules.Identity/*.csproj src/Modules/Identity/TunisiaEInvoicing.Modules.Identity/
COPY src/Apps/TunisiaEInvoicing.Api/*.csproj src/Apps/TunisiaEInvoicing.Api/
COPY src/Apps/TunisiaEInvoicing.MockTtnGateway/*.csproj src/Apps/TunisiaEInvoicing.MockTtnGateway/
COPY tests/TunisiaEInvoicing.ArchitectureTests/*.csproj tests/TunisiaEInvoicing.ArchitectureTests/
COPY tests/TunisiaEInvoicing.Api.UnitTests/*.csproj tests/TunisiaEInvoicing.Api.UnitTests/
COPY tests/TunisiaEInvoicing.Api.IntegrationTests/*.csproj tests/TunisiaEInvoicing.Api.IntegrationTests/
COPY tests/TunisiaEInvoicing.Taxation.UnitTests/*.csproj tests/TunisiaEInvoicing.Taxation.UnitTests/
COPY tests/TunisiaEInvoicing.Compliance.Teif.UnitTests/*.csproj tests/TunisiaEInvoicing.Compliance.Teif.UnitTests/
COPY tests/TunisiaEInvoicing.Invoicing.UnitTests/*.csproj tests/TunisiaEInvoicing.Invoicing.UnitTests/
COPY tests/TunisiaEInvoicing.Identity.UnitTests/*.csproj tests/TunisiaEInvoicing.Identity.UnitTests/
COPY tests/TunisiaEInvoicing.Invoicing.IntegrationTests/*.csproj tests/TunisiaEInvoicing.Invoicing.IntegrationTests/
COPY tests/TunisiaEInvoicing.Identity.IntegrationTests/*.csproj tests/TunisiaEInvoicing.Identity.IntegrationTests/
COPY tests/TunisiaEInvoicing.MockTtnGateway.IntegrationTests/*.csproj tests/TunisiaEInvoicing.MockTtnGateway.IntegrationTests/
COPY tests/TunisiaEInvoicing.Submission.UnitTests/*.csproj tests/TunisiaEInvoicing.Submission.UnitTests/
COPY tests/TunisiaEInvoicing.Submission.IntegrationTests/*.csproj tests/TunisiaEInvoicing.Submission.IntegrationTests/
COPY tests/TunisiaEInvoicing.Documents.UnitTests/*.csproj tests/TunisiaEInvoicing.Documents.UnitTests/

# Restore dependencies
RUN dotnet restore TunisiaEInvoicing.sln

# Copy the rest of the source code (filtered by root .dockerignore)
COPY . .

# Publish the API application (default runtime image MUST NEVER contain MockTtnGateway)
FROM build AS publish-api
RUN dotnet publish src/Apps/TunisiaEInvoicing.Api/TunisiaEInvoicing.Api.csproj \
    -c Release \
    -o /app/publish \
    --no-restore

# Publish the Dev-only MOCK TTN gateway host separately
FROM build AS publish-mock
RUN dotnet publish src/Apps/TunisiaEInvoicing.MockTtnGateway/TunisiaEInvoicing.MockTtnGateway.csproj \
    -c Release \
    -o /app/mock-publish \
    --no-restore

# ==========================================
# Stage 2a: Mock TTN Gateway Runtime (Dev-only target: --target mock-ttn)
# ==========================================
FROM mcr.microsoft.com/dotnet/aspnet:11.0@sha256:5cc5fe85eb117efd296c76547c44d24ff2aea1e90000a881f0a1c15748efda60 AS mock-ttn
WORKDIR /app

COPY --from=publish-mock /app/mock-publish .

USER $APP_UID

ENV ASPNETCORE_HTTP_PORTS=5100
EXPOSE 5100

HEALTHCHECK --interval=10s --timeout=3s --start-period=5s --retries=3 \
    CMD ["dotnet", "/app/TunisiaEInvoicing.MockTtnGateway.dll", "--healthcheck"]

ENTRYPOINT ["dotnet", "TunisiaEInvoicing.MockTtnGateway.dll"]

# ==========================================
# Stage 2b: Production API Runtime (Default final stage, non-root, NO MockTtnGateway)
# ==========================================
FROM mcr.microsoft.com/dotnet/aspnet:11.0@sha256:5cc5fe85eb117efd296c76547c44d24ff2aea1e90000a881f0a1c15748efda60 AS runtime
WORKDIR /app

# Published files can stay root-owned: the app only needs to read them.
COPY --from=publish-api /app/publish .

# The official .NET images ship a non-root user "app" and set APP_UID for it.
# A numeric USER also lets Kubernetes verify "runAsNonRoot" later.
USER $APP_UID

ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "TunisiaEInvoicing.Api.dll"]