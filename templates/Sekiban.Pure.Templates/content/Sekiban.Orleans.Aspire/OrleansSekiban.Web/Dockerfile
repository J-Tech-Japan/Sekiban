FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS base
WORKDIR /app

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

# Copy only the project files needed for the Web project
COPY OrleansSekiban.Web/*.csproj ./OrleansSekiban.Web/
COPY OrleansSekiban.Domain/*.csproj ./OrleansSekiban.Domain/
COPY OrleansSekiban.ServiceDefaults/*.csproj ./OrleansSekiban.ServiceDefaults/

# Restore only the Web project and its dependencies
RUN dotnet restore OrleansSekiban.Web/OrleansSekiban.Web.csproj

COPY . .
RUN dotnet publish OrleansSekiban.Web/OrleansSekiban.Web.csproj -c Release -o /app/publish --self-contained false

FROM base AS final
WORKDIR /app
COPY --from=build /app/publish .

# Expose the port for the web app
EXPOSE 8080

ENTRYPOINT ["dotnet", "OrleansSekiban.Web.dll"]
