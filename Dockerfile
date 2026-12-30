# DeveUpdater server, on the ASP.NET runtime only: no .NET SDK in the image. Dampf (the app with every game) is built
# here once for every system, without any server's details; the server puts its own address and key at the end of it
# when it is downloaded (see BrandingTrailer). The image also has the uploader (the deveupdater command line tool) for
# Windows and Linux, x64 and ARM, for download from the dashboard.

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

# Dampf: built once, on the machine that builds the image, for every system: /dampf/{rid}/Dampf(.exe), and its version.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS dampf
ARG BUILD_VERSION=1.0.0
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY Assets/ Assets/
COPY DeveUpdater.Core/ DeveUpdater.Core/
COPY DeveUpdater.Client/ DeveUpdater.Client/
RUN for rid in win-x64 win-arm64 linux-x64 linux-arm64; do \
      dotnet publish DeveUpdater.Client/DeveUpdater.Client.csproj -c Release -r $rid --self-contained \
        -p:PublishSingleFile=true -p:PublishTrimmed=true -p:PublishReadyToRun=true -p:IncludeNativeLibrariesForSelfExtract=true \
        -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:BrandingIcon=/src/Assets/dampf.ico \
        -p:Version=${BUILD_VERSION} -o /publish/$rid || exit 1; \
      mkdir -p /dampf/$rid; \
      case $rid in \
        win-*) mv /publish/$rid/DeveUpdater.Client.exe /dampf/$rid/Dampf.exe ;; \
        *) mv /publish/$rid/DeveUpdater.Client /dampf/$rid/Dampf ;; \
      esac || exit 1; \
    done && echo "${BUILD_VERSION}" > /dampf/version.txt

# The server: plain .NET, the same for x64 and ARM, so also built on the machine that builds the image.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG BUILD_VERSION=1.0.0
WORKDIR /src
COPY . .
RUN dotnet publish DeveUpdater.Server/DeveUpdater.Server.csproj -c Release -o /app -p:Version=${BUILD_VERSION}

# The ASP.NET runtime image listens on port 8080 already (ASPNETCORE_HTTP_PORTS).
FROM mcr.microsoft.com/dotnet/aspnet:11.0
ENV DATA_DIR=/data
COPY --from=build /app /app
COPY --from=uploader /uploader /app/uploader
COPY --from=dampf /dampf /app/dampf
VOLUME /data
EXPOSE 8080
ENTRYPOINT ["dotnet", "/app/DeveUpdater.Server.dll"]
