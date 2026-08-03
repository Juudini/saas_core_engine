# Pinned to a specific patch tag rather than the floating 10.0: a rebuild months
# from now must produce the same base image, and "it worked yesterday" is not a
# supply-chain guarantee. Bump deliberately.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.4-noble AS base
WORKDIR /app
EXPOSE 8080

# This stage builds and publishes the service.
FROM mcr.microsoft.com/dotnet/sdk:10.0.104-noble AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["Directory.Build.props", "Directory.Packages.props", "./"]
COPY ["src/Services/SaaS.CoreEngine.Api/SaaS.CoreEngine.Api.csproj", "src/Services/SaaS.CoreEngine.Api/"]
COPY ["src/Services/Catalog.Admin/Catalog.Admin.csproj", "src/Services/Catalog.Admin/"]
COPY ["src/BuildingBlocks/BuildingBlocks.MultiTenancy/BuildingBlocks.MultiTenancy.csproj", "src/BuildingBlocks/BuildingBlocks.MultiTenancy/"]
RUN dotnet restore "./src/Services/SaaS.CoreEngine.Api/SaaS.CoreEngine.Api.csproj"
COPY . .
WORKDIR "/src/src/Services/SaaS.CoreEngine.Api"
# Publish directly - the separate build stage only produced output that was
# thrown away, doubling compile time on every image build.
RUN dotnet publish "./SaaS.CoreEngine.Api.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=build /app/publish .

# Non-root, after the COPY so the app directory is not writable by the runtime
# user - a process that cannot rewrite its own binaries is one less foothold.
USER $APP_UID

# Uses the liveness endpoint that exists precisely for this: no database checks,
# so a tenant outage can never mark the container itself unhealthy (SDD 8).
HEALTHCHECK --interval=10s --timeout=3s --start-period=20s --retries=5 \
    CMD wget --spider -q http://localhost:8080/health/live || exit 1

ENTRYPOINT ["dotnet", "SaaS.CoreEngine.Api.dll"]
