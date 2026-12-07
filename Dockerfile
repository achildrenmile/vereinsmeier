# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Vereinsmeier.slnx ./
COPY src/Vereinsmeier.Api/Vereinsmeier.Api.csproj src/Vereinsmeier.Api/
RUN dotnet restore src/Vereinsmeier.Api/Vereinsmeier.Api.csproj
COPY src/ src/
RUN dotnet publish src/Vereinsmeier.Api/Vereinsmeier.Api.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
EXPOSE 8080
USER 1654
ENTRYPOINT ["dotnet", "Vereinsmeier.Api.dll"]
