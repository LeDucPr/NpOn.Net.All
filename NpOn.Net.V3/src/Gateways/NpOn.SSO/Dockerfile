FROM scratch AS npon-feed

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled AS final
WORKDIR /app
EXPOSE 14023
EXPOSE 15023

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
ARG NPON_FEED_VERSION=""
ARG NPON_NUGET_USER=x-access-token
WORKDIR /src

COPY ["NuGet.Config", "./"]
COPY ["Directory.Build.props", "./"]
COPY ["Directory.Build.targets", "./"]
COPY ["Directory.Packages.props", "./"]
COPY ["src/Gateways/NpOn.SSO/", "src/Gateways/NpOn.SSO/"]
COPY ["src/Services/Account/Definitions/", "src/Services/Account/Definitions/"]
COPY ["src/Services/Account/Contract/", "src/Services/Account/Contract/"]
COPY ["src/Services/Account/Service/NpOn.IAccountService/", "src/Services/Account/Service/NpOn.IAccountService/"]
COPY ["src/Services/Tracker/Definitions/", "src/Services/Tracker/Definitions/"]
COPY ["src/Services/Tracker/Contract/", "src/Services/Tracker/Contract/"]
COPY ["src/Services/Tracker/Service/NpOn.ITrackerService/", "src/Services/Tracker/Service/NpOn.ITrackerService/"]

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
    dotnet restore "src/Gateways/NpOn.SSO/NpOn.SSO.csproj" ${EXTRA_PROPS}

WORKDIR "/src/src/Gateways/NpOn.SSO"
RUN set -eu; \
    EXTRA_PROPS="$(cat /tmp/npon_restore_props)"; \
    dotnet publish "./NpOn.SSO.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false --no-restore ${EXTRA_PROPS}

FROM final
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "NpOn.SSO.dll"]
