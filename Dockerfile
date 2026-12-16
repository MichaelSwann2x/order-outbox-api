FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY Directory.Build.props ./
COPY src/OrderOutbox.Core/OrderOutbox.Core.csproj src/OrderOutbox.Core/
COPY src/OrderOutbox.Infrastructure/OrderOutbox.Infrastructure.csproj src/OrderOutbox.Infrastructure/
COPY src/OrderOutbox.Api/OrderOutbox.Api.csproj src/OrderOutbox.Api/
RUN dotnet restore src/OrderOutbox.Api/OrderOutbox.Api.csproj

COPY src/OrderOutbox.Core/ src/OrderOutbox.Core/
COPY src/OrderOutbox.Infrastructure/ src/OrderOutbox.Infrastructure/
COPY src/OrderOutbox.Api/ src/OrderOutbox.Api/
RUN dotnet publish src/OrderOutbox.Api/OrderOutbox.Api.csproj -c Release -o /app/publish --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "OrderOutbox.Api.dll"]
