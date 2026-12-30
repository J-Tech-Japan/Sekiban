FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build

WORKDIR /src

COPY *.sln ./
COPY OrleansSekiban.ApiService/*.csproj ./OrleansSekiban.ApiService/
COPY OrleansSekiban.Domain/*.csproj ./OrleansSekiban.Domain/
COPY OrleansSekiban.ServiceDefaults/*.csproj ./OrleansSekiban.ServiceDefaults/
COPY OrleansSekiban.AppHost/*.csproj ./OrleansSekiban.AppHost/
COPY OrleansSekiban.Web/*.csproj ./OrleansSekiban.Web/
COPY OrleansSekiban.Unit/*.csproj ./OrleansSekiban.Unit/
COPY OrleansSekiban.Playwright/*.csproj ./OrleansSekiban.Playwright/

RUN dotnet restore

COPY . .

RUN dotnet publish OrleansSekiban.ApiService/OrleansSekiban.ApiService.csproj -c Release -o /app/publish \
    /p:CopyLocalLockFileAssemblies=true \
    /p:PreserveCompilationContext=true \
    /p:PublishTrimmed=false

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime

WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "OrleansSekiban.ApiService.dll"]
