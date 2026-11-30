FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/InventoryAssistant/InventoryAssistant.csproj src/InventoryAssistant/packages.lock.json ./
RUN dotnet restore --locked-mode
COPY src/InventoryAssistant/ ./
RUN dotnet publish --configuration Release --no-restore --output /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
RUN mkdir -p /data && chown app:app /data
ENV ASPNETCORE_HTTP_PORTS=8080 \
    INVENTORY_Database__Path=/data/inventory.db
EXPOSE 8080
USER app
ENTRYPOINT ["dotnet", "InventoryAssistant.dll"]

FROM runtime AS prebuilt
COPY --from=published / ./

FROM runtime AS production
COPY --from=build /app/ ./
