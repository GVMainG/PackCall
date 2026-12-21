# См. статью по ссылке https://aka.ms/customizecontainer, чтобы узнать как настроить контейнер отладки и как Visual Studio использует этот Dockerfile для создания образов для ускорения отладки.

# Этот этап используется при запуске из VS в быстром режиме (по умолчанию для конфигурации отладки)
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
USER $APP_UID
WORKDIR /app
EXPOSE 8080


# Этот этап используется для сборки проекта службы
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["src/PackCall.Api/PackCall.Api.csproj", "src/PackCall.Api/"]
COPY ["src/PackCall.Core/PackCall.Core.csproj", "src/PackCall.Core/"]
COPY ["src/PackCall.Infrastructure/PackCall.Infrastructure.csproj", "src/PackCall.Infrastructure/"]
COPY ["src/PackCall.Operators/PackCall.Operators.csproj", "src/PackCall.Operators/"]
RUN dotnet restore "./src/PackCall.Api/PackCall.Api.csproj"
COPY . .
WORKDIR "/src/src/PackCall.Api"
RUN dotnet build "./PackCall.Api.csproj" -c $BUILD_CONFIGURATION -o /app/build

# Этот этап используется для публикации проекта службы, который будет скопирован на последний этап
FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "./PackCall.Api.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

# Этот этап используется в рабочей среде или при запуске из VS в обычном режиме (по умолчанию, когда конфигурация отладки не используется)
FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "PackCall.Api.dll"]
