# Liunium API container image.
# Build from the standalone Liunium repository root:
#   docker build -f Api/Dockerfile -t liunium-api:0.1.0 .

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY . ./Liunium/
RUN dotnet restore Liunium/Api/Liunium.Api.csproj
RUN dotnet publish Liunium/Api/Liunium.Api.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

# SQLite database and kernel-owned file stores (sessions/tasks/events/artifacts)
# live under one mountable root.
ENV ASPNETCORE_URLS=http://0.0.0.0:48731 \
    TinadecPersistence__Sqlite__DatabasePath=/data/liunium.db \
    TinadecPersistence__DataRoot=/data
VOLUME /data
EXPOSE 48731
ENTRYPOINT ["dotnet", "Liunium.Api.dll"]
