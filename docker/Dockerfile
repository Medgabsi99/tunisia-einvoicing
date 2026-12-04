# ==========================================
# Stage 1: Build & Publish
# ==========================================
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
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

# Restore dependencies
RUN dotnet restore TunisiaEInvoicing.sln

# Copy the rest of the source code (filtered by root .dockerignore)
COPY . .

# Publish the API application
RUN dotnet publish src/Apps/TunisiaEInvoicing.Api/TunisiaEInvoicing.Api.csproj \
    -c Release \
    -o /app/publish \
    --no-restore

# ==========================================
# Stage 2: Runtime (Multi-stage non-root)
# ==========================================
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# Published files can stay root-owned: the app only needs to read them.
COPY --from=build /app/publish .

# The official .NET images ship a non-root user "app" and set APP_UID for it.
# A numeric USER also lets Kubernetes verify "runAsNonRoot" later.
USER $APP_UID

ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "TunisiaEInvoicing.Api.dll"]