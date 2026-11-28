# Build context: services/ (docker build -f IngestSvc/Dockerfile services/)
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props ./
COPY Stand.Contracts/src/Stand.Contracts/Stand.Contracts.csproj Stand.Contracts/src/Stand.Contracts/
COPY IngestSvc/src/IngestSvc/IngestSvc.csproj IngestSvc/src/IngestSvc/
RUN dotnet restore IngestSvc/src/IngestSvc/IngestSvc.csproj

COPY Stand.Contracts/src/ Stand.Contracts/src/
COPY IngestSvc/src/ IngestSvc/src/
RUN dotnet publish IngestSvc/src/IngestSvc/IngestSvc.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
EXPOSE 8081
ENV ASPNETCORE_URLS=http://+:8081
USER app
HEALTHCHECK --interval=10s --timeout=5s --start-period=15s --retries=5 \
    CMD bash -c 'exec 3<>/dev/tcp/127.0.0.1/8081 && printf "GET /health HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n" >&3 && grep -q "200 OK" <&3'
ENTRYPOINT ["dotnet", "IngestSvc.dll"]
