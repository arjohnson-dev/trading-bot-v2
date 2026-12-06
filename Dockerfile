FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source

COPY src/api/api.csproj src/api/
RUN dotnet restore src/api/api.csproj

COPY src/api/ src/api/
RUN dotnet publish src/api/api.csproj -c Release --no-restore -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
ENV ASPNETCORE_ENVIRONMENT=Production
COPY --from=build /app/publish .
USER $APP_UID
EXPOSE 8080

# Railway supplies PORT. Explicit --urls overrides the local loopback default.
# exec forwards shutdown signals to .NET so hosted services can stop gracefully.
CMD ["sh", "-c", "exec dotnet api.dll --urls \"http://0.0.0.0:${PORT:-8080}\""]
