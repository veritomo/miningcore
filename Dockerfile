FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0-noble AS build
ARG TARGETARCH
WORKDIR /src

RUN apt-get update && \
    apt-get install -y --no-install-recommends clang zlib1g-dev && \
    rm -rf /var/lib/apt/lists/*

COPY src/Directory.Build.props src/
COPY src/Directory.Packages.props src/
COPY src/Miningcore/Miningcore.csproj src/Miningcore/

RUN case "${TARGETARCH}" in \
        arm64) RID=linux-arm64 ;; \
        *) RID=linux-x64 ;; \
    esac && \
    dotnet restore src/Miningcore/Miningcore.csproj -r "${RID}"

COPY src/Miningcore/ src/Miningcore/

RUN case "${TARGETARCH}" in \
        arm64) RID=linux-arm64 ;; \
        *) RID=linux-x64 ;; \
    esac && \
    dotnet publish src/Miningcore/Miningcore.csproj -c Release -r "${RID}" --no-restore -p:StripSymbols=true -o /app/publish

FROM mcr.microsoft.com/dotnet/runtime-deps:11.0-noble-chiseled AS runtime
WORKDIR /app

COPY --from=build /app/publish/Miningcore /app/Miningcore

USER $APP_UID
EXPOSE 3333 4000
ENTRYPOINT ["/app/Miningcore"]
CMD ["-c", "/app/config.json"]
