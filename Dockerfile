FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ["src/Underwriting.Api/Underwriting.Api.csproj", "src/Underwriting.Api/"]
COPY ["src/Underwriting.Contracts/Underwriting.Contracts.csproj", "src/Underwriting.Contracts/"]
RUN dotnet restore "src/Underwriting.Api/Underwriting.Api.csproj"

COPY . .
RUN dotnet publish "src/Underwriting.Api/Underwriting.Api.csproj" \
    --configuration Release \
    --output /app/publish \
    --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app/publish .

ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "Underwriting.Api.dll"]
