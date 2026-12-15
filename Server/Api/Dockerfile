# Build context: the repository root, so that Directory.Packages.props (central package
# management) and global.json are available, e.g. `docker build -f Server/Api/Dockerfile .`
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
WORKDIR /app
ENV ASPNETCORE_URLS=http://+:80
# Memory before throughput, however the image is started (see
# docs/developer/06-memory.md): one GC heap instead of one per core,
# compacting sooner, a GC heap limit of 512 MB as a safety net (an upload takes well below 100 MB),
# no instrumented code for profile-guided optimization, and two malloc arenas instead of eight
# per core for the native threads (librdkafka, Npgsql).
ENV DOTNET_gcServer=0 \
    DOTNET_GCConserveMemory=5 \
    DOTNET_GCHeapHardLimit=0x20000000 \
    DOTNET_TieredPGO=0 \
    MALLOC_ARENA_MAX=2
EXPOSE 80

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ["global.json", "Directory.Build.props", "Directory.Packages.props", "./"]
COPY ["Server/Api/Api.csproj", "Server/Api/"]
COPY ["Server/Domain/Domain.csproj", "Server/Domain/"]
COPY ["Packages/Contracts/Contracts.csproj", "Packages/Contracts/"]
COPY ["Server/Infrastructure/Infrastructure.csproj", "Server/Infrastructure/"]

RUN --mount=type=secret,id=nugetconfig \
    dotnet restore "Server/Api/Api.csproj" --configfile /run/secrets/nugetconfig

COPY Server/ Server/
COPY Packages/ Packages/

WORKDIR "/src/Server/Api"
RUN dotnet build "Api.csproj" -c Release --no-restore -o /app/build

FROM build AS publish
RUN dotnet publish "Api.csproj" -c Release --no-restore -o /app/publish

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "Gaeco.Ontology.Api.dll"]
