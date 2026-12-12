FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY SoundRelay.Server/*.csproj SoundRelay.Server/
RUN dotnet restore SoundRelay.Server -p:NuGetAuditMode=all -warnaserror:NU1900,NU1901,NU1902,NU1903,NU1904,NU1905
COPY SoundRelay.Server/*.cs SoundRelay.Server/
COPY SoundRelay/Listener/ SoundRelay/Listener/
COPY Branding/Sound-Relay-Icon.svg Branding/
RUN dotnet publish SoundRelay.Server -c Release --no-restore -p:UseAppHost=false -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out/ ./
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
HEALTHCHECK --interval=20s --timeout=4s --start-period=10s --retries=3 CMD ["dotnet", "SoundRelay.Server.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "SoundRelay.Server.dll"]
