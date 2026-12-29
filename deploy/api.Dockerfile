# STYRIMP API image. Build context: repository root.
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
WORKDIR /src
COPY src/Platform.API/Platform.API.csproj src/Platform.API/
COPY src/Platform.Core/Platform.Core.csproj src/Platform.Core/
COPY src/Platform.Devices/Platform.Devices.csproj src/Platform.Devices/
RUN dotnet restore src/Platform.API/Platform.API.csproj
COPY src/ src/
RUN dotnet publish src/Platform.API/Platform.API.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:482bca7e7729e4a3231f67968b91a9ae167943e8d9f1c9b3e8f4ec0216c3afeb
WORKDIR /app
RUN test "$APP_UID" = 1654 \
    && test "$(id -g app)" = 1654 \
    && groupadd -g 1400 styrimp-secrets \
    && usermod -aG styrimp-secrets app \
    && mkdir -p /var/lib/styrimp/access-record /var/lib/styrimp/storage /var/lib/styrimp/client-secrets \
    && chown -R "$APP_UID" /var/lib/styrimp \
    && chown "$APP_UID":1400 /var/lib/styrimp/client-secrets \
    && chmod 0700 /var/lib/styrimp/access-record \
    && chmod 2750 /var/lib/styrimp/client-secrets
COPY --from=build /app ./
COPY LICENSE THIRD-PARTY-NOTICES.md platform-frontend/public/third-party-licenses.txt ./
ENV ASPNETCORE_HTTP_PORTS=8080 \
    STORAGE_ROOT=/var/lib/styrimp/storage
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Platform.API.dll"]
