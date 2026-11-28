# Build context: services/ (docker build -f JobSvc/Dockerfile services/)
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props ./
COPY Stand.Contracts/src/Stand.Contracts/Stand.Contracts.csproj Stand.Contracts/src/Stand.Contracts/
COPY JobSvc/src/JobSvc/JobSvc.csproj JobSvc/src/JobSvc/
RUN dotnet restore JobSvc/src/JobSvc/JobSvc.csproj

COPY Stand.Contracts/src/ Stand.Contracts/src/
COPY JobSvc/src/ JobSvc/src/
RUN dotnet publish JobSvc/src/JobSvc/JobSvc.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
EXPOSE 8080
ENV ASPNETCORE_URLS=http://+:8080
USER app
HEALTHCHECK --interval=10s --timeout=5s --start-period=20s --retries=5 \
    CMD bash -c 'exec 3<>/dev/tcp/127.0.0.1/8080 && printf "GET /health HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n" >&3 && grep -q "200 OK" <&3'
ENTRYPOINT ["dotnet", "JobSvc.dll"]
