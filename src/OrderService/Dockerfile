# Construire în două etape: SDK-ul compilează, imaginea finală conține doar runtime-ul ASP.NET Core.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props ./
COPY protos/ protos/
COPY src/Shared/ src/Shared/
COPY src/OrderService/ src/OrderService/
RUN dotnet publish src/OrderService/OrderService.csproj -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
RUN mkdir -p /app/data && chown $APP_UID /app/data
COPY --from=build /app/publish .
# Containerul rulează cu un utilizator obișnuit, nu ca root.
USER $APP_UID
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "OrderService.dll"]
