FROM scratch AS npon-feed

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled AS final
WORKDIR /app
EXPOSE 40003
EXPOSE 40013

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
ARG NPON_FEED_VERSION=""
ARG NPON_NUGET_USER=x-access-token
WORKDIR /src

COPY ["NuGet.Config", "./"]
COPY ["Directory.Build.props", "./"]
COPY ["Directory.Build.targets", "./"]
COPY ["Directory.Packages.props", "./"]
COPY ["src/Shared/NpOn.LocalQueryCatalog/", "src/Shared/NpOn.LocalQueryCatalog/"]
COPY ["src/Services/Tracker/", "src/Services/Tracker/"]

RUN --mount=type=bind,from=npon-feed,target=/npon-feed \
    --mount=type=secret,id=npon_nuget_token,required=false \
    set -eu; \
    EXTRA_PROPS="-p:UseLocalProjectReferences=false"; \
    FEED_VER="${NPON_FEED_VERSION}"; \
    if ls /npon-feed/*.nupkg >/dev/null 2>&1; then \
        dotnet nuget remove source npon-local --configfile NuGet.Config >/dev/null 2>&1 || true; \
        dotnet nuget add source /npon-feed --name npon-local --configfile NuGet.Config; \
        if [ -z "${FEED_VER}" ] && [ -f /npon-feed/.npon-feed-version ]; then \
            FEED_VER="$(tr -d '[:space:]' < /npon-feed/.npon-feed-version)"; \
        fi; \
    elif [ -f /run/secrets/npon_nuget_token ]; then \
        NPON_NUGET_TOKEN="$(tr -d '[:space:]' < /run/secrets/npon_nuget_token)"; \
        if [ -n "${NPON_NUGET_TOKEN}" ]; then \
            export NPON_NUGET_USER="${NPON_NUGET_USER:-x-access-token}"; \
            export NPON_NUGET_TOKEN; \
            dotnet nuget enable source npon-github --configfile NuGet.Config >/dev/null 2>&1 || true; \
        fi; \
    fi; \
    if [ -n "${FEED_VER}" ]; then \
        EXTRA_PROPS="${EXTRA_PROPS} -p:NpOnPackageVersion=${FEED_VER} -p:NpOnCoreVersion=${FEED_VER} -p:NpOnCoreInfrasVersion=${FEED_VER} -p:NpOnPlatformVersion=${FEED_VER}"; \
    fi; \
    printf '%s\n' "${EXTRA_PROPS}" > /tmp/npon_restore_props; \
    dotnet restore "src/Services/Tracker/Service/NpOn.TrackerService/NpOn.TrackerService.csproj" ${EXTRA_PROPS}

WORKDIR "/src/src/Services/Tracker/Service/NpOn.TrackerService"
RUN set -eu; \
    EXTRA_PROPS="$(cat /tmp/npon_restore_props)"; \
    dotnet publish "./NpOn.TrackerService.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false --no-restore ${EXTRA_PROPS}

FROM final
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "NpOn.TrackerService.dll"]
