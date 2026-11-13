# Estágio 1: Build da aplicação Corvus.Server (.NET 10)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ["Corvus.Server/Corvus.Server.csproj", "Corvus.Server/"]
RUN dotnet restore "Corvus.Server/Corvus.Server.csproj"

COPY ["Corvus.Server/", "Corvus.Server/"]
COPY ["publish/CorvusSetup.exe", "publish/"]
RUN dotnet publish "Corvus.Server/Corvus.Server.csproj" -c Release -o /app/publish /p:UseAppHost=false

# Estágio 2: Runtime enxuto ASP.NET Core (.NET 10)
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

ENV PORT=10000
EXPOSE 10000

COPY --from=build /app/publish .
COPY ["releases/*.json", "releases/RELEASES", "releases/*.nupkg", "updates/"]
ENTRYPOINT ["dotnet", "Corvus.Server.dll"]

