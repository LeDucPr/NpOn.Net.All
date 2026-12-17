FROM scratch AS npon-feed

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled AS final
WORKDIR /app
EXPOSE 40004
EXPOSE 40104

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
ARG NPON_FEED_VERSION=""
WORKDIR /src

COPY ["NuGet.Config", "./"]
COPY ["Directory.Build.props", "./"]
COPY ["Directory.Build.targets", "./"]
COPY ["Directory.Packages.props", "./"]
COPY ["src/Shared/NpOn.LocalQueryCatalog/", "src/Shared/NpOn.LocalQueryCatalog/"]
COPY ["src/Services/Account/", "src/Services/Account/"]
COPY ["src/Services/Tracker/Definitions/", "src/Services/Tracker/Definitions/"]
COPY ["src/Services/Tracker/Contract/", "src/Services/Tracker/Contract/"]
COPY ["src/Services/Tracker/Service/NpOn.ITrackerService/", "src/Services/Tracker/Service/NpOn.ITrackerService/"]

RUN --mount=type=bind,from=npon-feed,target=/npon-feed \
    if ls /npon-feed/*.nupkg >/dev/null 2>&1; then \
      dotnet nuget add source /npon-feed --name npon-local --configfile NuGet.Config && \
      FEED_VER="${NPON_FEED_VERSION:-$(cat /npon-feed/.npon-feed-version 2>/dev/null || true)}" && \
      if [ -n "$FEED_VER" ]; then \
        dotnet restore "src/Services/Account/Service/NpOn.AccountService/NpOn.AccountService.csproj" --configfile NuGet.Config -p:UseLocalProjectReferences=false -p:NpOnPackageVersion="$FEED_VER" -p:NpOnCoreVersion="$FEED_VER" -p:NpOnCoreInfrasVersion="$FEED_VER" -p:NpOnPlatformVersion="$FEED_VER"; \
      else \
        dotnet restore "src/Services/Account/Service/NpOn.AccountService/NpOn.AccountService.csproj" --configfile NuGet.Config -p:UseLocalProjectReferences=false; \
      fi; \
    else \
      dotnet restore "src/Services/Account/Service/NpOn.AccountService/NpOn.AccountService.csproj" -p:UseLocalProjectReferences=false; \
    fi

WORKDIR "/src/src/Services/Account/Service/NpOn.AccountService"
RUN --mount=type=bind,from=npon-feed,target=/npon-feed \
    FEED_VER="${NPON_FEED_VERSION:-$(cat /npon-feed/.npon-feed-version 2>/dev/null || true)}" && \
    if [ -n "$FEED_VER" ]; then \
      dotnet publish "./NpOn.AccountService.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false --no-restore -p:UseLocalProjectReferences=false -p:NpOnPackageVersion="$FEED_VER" -p:NpOnCoreVersion="$FEED_VER" -p:NpOnCoreInfrasVersion="$FEED_VER" -p:NpOnPlatformVersion="$FEED_VER"; \
    else \
      dotnet publish "./NpOn.AccountService.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false --no-restore -p:UseLocalProjectReferences=false; \
    fi

FROM final
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "NpOn.AccountService.dll"]
