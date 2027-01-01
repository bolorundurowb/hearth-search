# syntax=docker/dockerfile:1

FROM node:22-bookworm-slim AS web-build
WORKDIR /src/web

COPY web/package.json web/package-lock.json ./
RUN npm ci --ignore-scripts

COPY web/ ./
COPY docs/design/hearth-search.html /src/docs/design/hearth-search.html
COPY assets/branding/ /src/assets/branding/
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS dotnet-build
ARG APP_VERSION=0.0.0-dev
ARG SOURCE_REVISION=
WORKDIR /src

COPY Directory.Build.props global.json ./
COPY src/HearthSearch.Api/HearthSearch.Api.csproj src/HearthSearch.Api/packages.lock.json src/HearthSearch.Api/
COPY src/HearthSearch.Core/HearthSearch.Core.csproj src/HearthSearch.Core/packages.lock.json src/HearthSearch.Core/
COPY src/HearthSearch.Crawling/HearthSearch.Crawling.csproj src/HearthSearch.Crawling/packages.lock.json src/HearthSearch.Crawling/
COPY src/HearthSearch.Indexing/HearthSearch.Indexing.csproj src/HearthSearch.Indexing/packages.lock.json src/HearthSearch.Indexing/
COPY src/HearthSearch.Infrastructure/HearthSearch.Infrastructure.csproj src/HearthSearch.Infrastructure/packages.lock.json src/HearthSearch.Infrastructure/
COPY src/HearthSearch.Search/HearthSearch.Search.csproj src/HearthSearch.Search/packages.lock.json src/HearthSearch.Search/

RUN dotnet restore src/HearthSearch.Api/HearthSearch.Api.csproj --locked-mode

COPY src/ src/
COPY LICENSE ./
COPY --from=web-build /src/src/HearthSearch.Api/wwwroot ./src/HearthSearch.Api/wwwroot

RUN dotnet publish src/HearthSearch.Api/HearthSearch.Api.csproj \
    --configuration Release \
    --no-restore \
    --output /app/publish \
    -p:Version=${APP_VERSION} \
    -p:SourceRevisionId=${SOURCE_REVISION} \
    && cp LICENSE /app/publish/LICENSE

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /data/db /data/index \
    && chown -R app:app /data

COPY --from=dotnet-build --chown=app:app /app/publish ./

ENV ASPNETCORE_HTTP_PORTS=4327 \
    Database__Path=/data/db/hearth.db \
    Indexing__Path=/data/index

EXPOSE 4327
VOLUME ["/data"]

USER app

HEALTHCHECK --interval=30s --timeout=5s --start-period=15s --retries=3 \
    CMD ["curl", "-fsS", "http://127.0.0.1:4327/health/ready"]

ENTRYPOINT ["dotnet", "HearthSearch.Api.dll"]
