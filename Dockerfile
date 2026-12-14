FROM mcr.microsoft.com/dotnet/sdk:6.0-jammy AS builder
WORKDIR /app

RUN apt-get update && \
    apt-get install -y --no-install-recommends \
        cmake \
        build-essential \
        libssl-dev \
        pkg-config \
        libboost-all-dev \
        libsodium-dev \
        libzmq5 \
        libzmq3-dev && \
    rm -rf /var/lib/apt/lists/*

COPY src/Miningcore.sln src/
COPY src/Miningcore/Miningcore.csproj src/Miningcore/
COPY src/Miningcore.Tests/Miningcore.Tests.csproj src/Miningcore.Tests/
RUN dotnet restore src

COPY . .
WORKDIR /app/src/Miningcore
RUN dotnet publish --no-restore -c Release --framework net6.0 -o /app/build

FROM mcr.microsoft.com/dotnet/aspnet:6.0-jammy
WORKDIR /app

RUN apt-get update && \
    apt-get install -y --no-install-recommends \
        libzmq5 \
        libzmq3-dev \
        libsodium-dev && \
    rm -rf /var/lib/apt/lists/* && \
    groupadd --system miningcore && \
    useradd --system --gid miningcore --home-dir /app --shell /usr/sbin/nologin miningcore

EXPOSE 4000-4090
COPY --from=builder --chown=miningcore:miningcore /app/build ./
USER miningcore
ENTRYPOINT ["./Miningcore"]
CMD ["-c", "config.json"]
