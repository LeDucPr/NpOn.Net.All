FROM scratch AS npon-feed

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled AS final
WORKDIR /app
EXPOSE 40003
EXPOSE 40013

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
ARG NPON_FEED_VERSION=""
ARG NPON_CORE_VERSION=""
ARG NPON_INFRAS_VERSION=""
ARG NPON_PLATFORM_VERSION=""
ARG NPON_PACKAGE_VERSION=""
ARG NPON_NUGET_USER=x-access-token
ARG NUGET_SOURCE_URL=""
WORKDIR /src

# Restore layer: copy MSBuild configuration and project files first for optimal Docker layer caching.
# TrackerService is strictly decoupled from AccountService and EdgeAuth/RabbitMQ (Static Stability).
COPY ["NuGet.Config", "./"]
COPY ["Directory.Build.props", "./"]
COPY ["Directory.Build.targets", "./"]
COPY ["Directory.Packages.props", "./"]
COPY ["src/Shared/NpOn.LocalQueryCatalog/NpOn.LocalQueryCatalog.csproj", "src/Shared/NpOn.LocalQueryCatalog/"]
COPY ["src/Services/Tracker/Definitions/NpOn.TrackerConstant/NpOn.TrackerConstant.csproj", "src/Services/Tracker/Definitions/NpOn.TrackerConstant/"]
COPY ["src/Services/Tracker/Definitions/NpOn.TrackerEnum/NpOn.TrackerEnum.csproj", "src/Services/Tracker/Definitions/NpOn.TrackerEnum/"]
COPY ["src/Services/Tracker/Contract/NpOn.TrackerServiceCommand/NpOn.TrackerServiceCommand.csproj", "src/Services/Tracker/Contract/NpOn.TrackerServiceCommand/"]
COPY ["src/Services/Tracker/Contract/NpOn.TrackerServiceDomain/NpOn.TrackerServiceDomain.csproj", "src/Services/Tracker/Contract/NpOn.TrackerServiceDomain/"]
COPY ["src/Services/Tracker/Contract/NpOn.TrackerServiceReadModel/NpOn.TrackerServiceReadModel.csproj", "src/Services/Tracker/Contract/NpOn.TrackerServiceReadModel/"]
COPY ["src/Services/Tracker/StorageAdapter/NpOn.TrackerStorageAdapter/NpOn.TrackerStorageAdapter.csproj", "src/Services/Tracker/StorageAdapter/NpOn.TrackerStorageAdapter/"]
COPY ["src/Services/Tracker/Service/NpOn.ITrackerService/NpOn.ITrackerService.csproj", "src/Services/Tracker/Service/NpOn.ITrackerService/"]
COPY ["src/Services/Tracker/Service/NpOn.TrackerService/NpOn.TrackerService.csproj", "src/Services/Tracker/Service/NpOn.TrackerService/"]

RUN --mount=type=bind,from=npon-feed,target=/npon-feed \
    --mount=type=secret,id=npon_nuget_token,required=false \
    set -eu; \
    EXTRA_PROPS="-p:UseLocalProjectReferences=false -p:NpOnDisableLocalFeed=true"; \
    FALLBACK_VER="${NPON_FEED_VERSION:-${NPON_PACKAGE_VERSION}}"; \
    if ls /npon-feed/*.nupkg >/dev/null 2>&1; then \
        dotnet nuget remove source npon-local --configfile NuGet.Config >/dev/null 2>&1 || true; \
        dotnet nuget add source /npon-feed --name npon-local --configfile NuGet.Config; \
        if [ -z "${FALLBACK_VER}" ] && [ -f /npon-feed/.npon-feed-version ]; then \
            FALLBACK_VER="$(tr -d '[:space:]' < /npon-feed/.npon-feed-version)"; \
        fi; \
    elif [ -f /run/secrets/npon_nuget_token ]; then \
        NPON_NUGET_TOKEN="$(tr -d '[:space:]' < /run/secrets/npon_nuget_token)"; \
        if [ -n "${NPON_NUGET_TOKEN}" ]; then \
            export NPON_NUGET_USER="${NPON_NUGET_USER:-x-access-token}"; \
            export NPON_NUGET_TOKEN; \
            if [ -n "${NUGET_SOURCE_URL}" ]; then \
                dotnet nuget update source npon-github --source "${NUGET_SOURCE_URL}" --configfile NuGet.Config >/dev/null; \
            fi; \
            dotnet nuget enable source npon-github --configfile NuGet.Config >/dev/null 2>&1 || true; \
        fi; \
    fi; \
    CORE_VER="${NPON_CORE_VERSION:-${FALLBACK_VER}}"; \
    INFRAS_VER="${NPON_INFRAS_VERSION:-${FALLBACK_VER}}"; \
    PLATFORM_VER="${NPON_PLATFORM_VERSION:-${FALLBACK_VER}}"; \
    if [ -n "${CORE_VER}" ]; then \
        EXTRA_PROPS="${EXTRA_PROPS} -p:NpOnCoreVersion=${CORE_VER}"; \
    fi; \
    if [ -n "${INFRAS_VER}" ]; then \
        EXTRA_PROPS="${EXTRA_PROPS} -p:NpOnCoreInfrasVersion=${INFRAS_VER}"; \
    fi; \
    if [ -n "${PLATFORM_VER}" ]; then \
        EXTRA_PROPS="${EXTRA_PROPS} -p:NpOnPlatformVersion=${PLATFORM_VER}"; \
    fi; \
    printf '%s\n' "${EXTRA_PROPS}" > /tmp/npon_restore_props; \
    dotnet restore "src/Services/Tracker/Service/NpOn.TrackerService/NpOn.TrackerService.csproj" --configfile NuGet.Config ${EXTRA_PROPS}

COPY ["src/Shared/NpOn.LocalQueryCatalog/", "src/Shared/NpOn.LocalQueryCatalog/"]
COPY ["src/Services/Tracker/", "src/Services/Tracker/"]

WORKDIR "/src/src/Services/Tracker/Service/NpOn.TrackerService"
RUN set -eu; \
    EXTRA_PROPS="$(cat /tmp/npon_restore_props)"; \
    VERSION_PROPS=""; \
    if [ -n "${NPON_PACKAGE_VERSION}" ]; then \
        VERSION_PROPS="-p:Version=${NPON_PACKAGE_VERSION} -p:PackageVersion=${NPON_PACKAGE_VERSION}"; \
    fi; \
    dotnet publish "./NpOn.TrackerService.csproj" -c "${BUILD_CONFIGURATION}" -o /app/publish /p:UseAppHost=false --no-restore ${EXTRA_PROPS} ${VERSION_PROPS}

FROM final
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "NpOn.TrackerService.dll"]
