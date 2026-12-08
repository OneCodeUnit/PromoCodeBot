FROM mcr.microsoft.com/dotnet/sdk:11.0 AS publish
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props ./
COPY src/PromoCodeBot/ src/PromoCodeBot/
RUN dotnet publish src/PromoCodeBot/PromoCodeBot.csproj -c Release -r linux-x64 --self-contained false \
    -p:ContinuousIntegrationBuild=true -p:UseAppHost=false -o /app/publish

FROM mcr.microsoft.com/dotnet/runtime:11.0 AS final
WORKDIR /app

COPY --from=publish /app/publish/ ./
RUN mkdir -p /app/data && chown "$APP_UID" /app/data

USER $APP_UID
ENTRYPOINT ["dotnet", "PromoCodeBot.dll"]
