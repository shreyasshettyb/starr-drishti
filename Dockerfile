# Stage 1: Build React 19 + Vite frontend
FROM docker.io/library/node:26-alpine AS frontend-build
WORKDIR /src/frontend
COPY frontend/package.json frontend/package-lock.json ./
RUN npm ci
COPY frontend/ ./
RUN npm run build

# Stage 2: Build & publish .NET 11 backend (non-CPM)
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS backend-build
WORKDIR /src
COPY Directory.Build.props ./
COPY src/StarrDrishti.Domain/StarrDrishti.Domain.csproj src/StarrDrishti.Domain/
COPY src/StarrDrishti.Application/StarrDrishti.Application.csproj src/StarrDrishti.Application/
COPY src/StarrDrishti.Infrastructure/StarrDrishti.Infrastructure.csproj src/StarrDrishti.Infrastructure/
COPY src/StarrDrishti.Api/StarrDrishti.Api.csproj src/StarrDrishti.Api/
RUN dotnet restore src/StarrDrishti.Api/StarrDrishti.Api.csproj

COPY src/ src/
COPY --from=frontend-build /src/src/StarrDrishti.Api/wwwroot src/StarrDrishti.Api/wwwroot
COPY rules/ rules/
COPY policies/ policies/
COPY db/ db/
COPY evals/expected/ evals/expected/

RUN dotnet publish src/StarrDrishti.Api/StarrDrishti.Api.csproj \
    -c Release \
    -o /app/publish \
    --no-restore

# Stage 3: Runtime image with curl for Docker Compose --wait healthcheck
FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
WORKDIR /app

RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*

COPY --from=backend-build /app/publish ./
COPY --from=backend-build /src/rules ./rules
COPY --from=backend-build /src/policies ./policies
COPY --from=backend-build /src/db ./db
COPY --from=backend-build /src/evals/expected ./evals/expected

RUN mkdir -p /data/files && chown -R $APP_UID:$APP_UID /data/files /app
USER $APP_UID

ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_ENVIRONMENT=Production \
    DOTNET_gcServer=0 \
    DOTNET_EnableDiagnostics=0

EXPOSE 8080
ENTRYPOINT ["dotnet", "StarrDrishti.Api.dll"]