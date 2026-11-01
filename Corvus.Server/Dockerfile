# Estágio 1: Build da aplicação Corvus.Server (.NET 10)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ["Corvus.Server.csproj", "./"]
RUN dotnet restore "Corvus.Server.csproj"

COPY . .
RUN dotnet publish "Corvus.Server.csproj" -c Release -o /app/publish /p:UseAppHost=false

# Estágio 2: Runtime enxuto ASP.NET Core (.NET 10)
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

ENV PORT=5050
EXPOSE 5050

COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "Corvus.Server.dll"]

