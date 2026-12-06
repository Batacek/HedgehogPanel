# Hedgehog Panel: build with the .NET 10 SDK, run on the smaller ASP.NET runtime image.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore first, so the packages layer is reused while only the code changes.
COPY global.json HedgehogPanel/HedgehogPanel.csproj ./
RUN mkdir HedgehogPanel && mv HedgehogPanel.csproj HedgehogPanel/ && dotnet restore HedgehogPanel/HedgehogPanel.csproj

COPY . .
RUN dotnet publish HedgehogPanel/HedgehogPanel.csproj -c Release --no-restore -o /app

# Alpine, because its OpenSSL (3.5) supports the post-quantum key exchange for TLS to the
# daemons; the default Ubuntu-based image ships OpenSSL 3.0, which does not.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine
WORKDIR /app
COPY --from=build /app .

# data/ holds the panel identity, the secret key, the setup code and the optional password
# pepper; keys/ the keys that protect sessions; logs/ the log files. All belong on volumes.
# keys/ is readable by the panel only. The panel runs as the image's unprivileged "app" user.
RUN mkdir -p /app/data /app/logs /app/keys && chown -R app:app /app/data /app/logs /app/keys \
    && chmod 700 /app/keys
USER app

ENV ASPNETCORE_ENVIRONMENT=Production
EXPOSE 5050
ENTRYPOINT ["dotnet", "HedgehogPanel.dll"]
