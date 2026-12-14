FROM mcr.microsoft.com/dotnet/sdk:11.0 AS builder
WORKDIR /app

COPY src/Directory.Build.props src/
COPY src/Directory.Packages.props src/
COPY src/Miningcore.sln src/
COPY src/Miningcore/Miningcore.csproj src/Miningcore/
COPY src/Miningcore.Tests/Miningcore.Tests.csproj src/Miningcore.Tests/
RUN dotnet restore src

COPY . .
WORKDIR /app/src/Miningcore
RUN dotnet publish --no-restore -c Release -o /app/build

FROM mcr.microsoft.com/dotnet/aspnet:11.0
WORKDIR /app

RUN groupadd --system miningcore && \
    useradd --system --gid miningcore --home-dir /app --shell /usr/sbin/nologin miningcore

EXPOSE 4000-4090
COPY --from=builder --chown=miningcore:miningcore /app/build ./
USER miningcore
ENTRYPOINT ["./Miningcore"]
CMD ["-c", "config.json"]
