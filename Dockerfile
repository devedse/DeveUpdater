# DeveUpdater server. The image keeps the .NET SDK and the downloader's source (with its packages restored), because the
# server builds a branded downloader per app: `dotnet publish` with the app's icon, name, address and signing key.
# It also has the uploader (the deveupdater command line tool) for Windows and Linux, x64 and ARM, for download from
# the dashboard.

# The uploader: built once, on the machine that builds the image (not under emulation), for every system.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS uploader
ARG BUILD_VERSION=1.0.0
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY DeveUpdater.Core/ DeveUpdater.Core/
COPY DeveUpdater.Cli/ DeveUpdater.Cli/
RUN for rid in win-x64 win-arm64 linux-x64 linux-arm64; do \
      dotnet publish DeveUpdater.Cli/DeveUpdater.Cli.csproj -c Release -r $rid --self-contained \
        -p:PublishSingleFile=true -p:PublishTrimmed=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none \
        -p:Version=${BUILD_VERSION} -o /uploader/$rid || exit 1; \
    done

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG BUILD_VERSION=1.0.0
WORKDIR /src
COPY . .
RUN dotnet publish DeveUpdater.Server/DeveUpdater.Server.csproj -c Release -o /app -p:Version=${BUILD_VERSION}

FROM mcr.microsoft.com/dotnet/sdk:11.0
ARG BUILD_VERSION=1.0.0
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 \
    ASPNETCORE_URLS=http://+:8080 \
    DATA_DIR=/data \
    DOWNLOADER_PROJECT=/src/DeveUpdater.Client/DeveUpdater.Client.csproj
WORKDIR /src
# Only what the downloader needs to build.
COPY global.json Directory.Build.props ./
COPY Assets/ Assets/
COPY DeveUpdater.Core/ DeveUpdater.Core/
COPY DeveUpdater.Client/ DeveUpdater.Client/
# Restore the packages for every system the server makes downloaders for (runtime, ReadyToRun compiler, trimmer,
# Avalonia), so that building one later needs no internet: Windows and Linux, and their ARM versions (offered as
# soon as a game has an ARM build). Only a restore: compiling here would take very long under emulation in the arm64
# build. The NuGet download cache is not needed afterwards.
RUN for rid in win-x64 win-arm64 linux-x64 linux-arm64; do \
      dotnet restore DeveUpdater.Client/DeveUpdater.Client.csproj -r $rid \
        -p:SelfContained=true -p:PublishSingleFile=true -p:PublishTrimmed=true -p:PublishReadyToRun=true || exit 1; \
    done && dotnet nuget locals http-cache --clear && rm -rf /tmp/NuGetScratch*
COPY --from=build /app /app
COPY --from=uploader /uploader /app/uploader
VOLUME /data
EXPOSE 8080
ENTRYPOINT ["dotnet", "/app/DeveUpdater.Server.dll"]
