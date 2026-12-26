ARG APP_SOURCE=publish
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS publish
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props ./
COPY src/PromoCodeBot/PromoCodeBot.csproj src/PromoCodeBot/
RUN dotnet restore src/PromoCodeBot/PromoCodeBot.csproj -r linux-x64 \
    -p:Configuration=Release -p:SelfContained=false -p:ContinuousIntegrationBuild=true -p:UseAppHost=false

COPY src/PromoCodeBot/ src/PromoCodeBot/
COPY LICENSE ./
RUN dotnet publish src/PromoCodeBot/PromoCodeBot.csproj -c Release -r linux-x64 --self-contained false --no-restore \
    -p:ContinuousIntegrationBuild=true -p:UseAppHost=false -o /app/publish

FROM scratch AS ci
COPY .ci-publish/ /app/publish/

FROM ${APP_SOURCE} AS selected

FROM mcr.microsoft.com/dotnet/runtime:11.0 AS final
WORKDIR /app
LABEL org.opencontainers.image.licenses="PolyForm-Noncommercial-1.0.0"

# The bot runs dotnet directly and does not use Ubuntu's standalone Pebble supervisor.
RUN rm -f /usr/bin/pebble \
    && apt-get update --error-on=any \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --only-upgrade --no-install-recommends login.defs passwd \
    && rm -rf /var/lib/apt/lists/*

COPY --from=selected /app/publish/ ./
RUN mkdir -p /app/data && chown "$APP_UID" /app/data

USER $APP_UID
ENV Health__Enabled=true
HEALTHCHECK --interval=30s --timeout=5s --start-period=45s --retries=2 \
    CMD test -n "$(find /tmp/promocodebot.heartbeat -mmin -2 -print 2>/dev/null)" || exit 1
ENTRYPOINT ["dotnet", "PromoCodeBot.dll"]
