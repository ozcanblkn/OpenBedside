# One Dockerfile for every service:  docker build --build-arg APP=Gateway .   |   --build-arg APP=Hub
ARG APP=Gateway

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG APP
WORKDIR /src
# restore first so the package layer is cached across source edits
COPY Directory.Build.props OpenBedside.slnx ./
COPY src/OpenBedside.Contracts/*.csproj src/OpenBedside.Contracts/
COPY src/OpenBedside.Core/*.csproj src/OpenBedside.Core/
COPY src/OpenBedside.Messaging/*.csproj src/OpenBedside.Messaging/
COPY src/OpenBedside.ServiceDefaults/*.csproj src/OpenBedside.ServiceDefaults/
COPY src/OpenBedside.Gateway/*.csproj src/OpenBedside.Gateway/
COPY src/OpenBedside.Hub/*.csproj src/OpenBedside.Hub/
RUN dotnet restore src/OpenBedside.${APP}/OpenBedside.${APP}.csproj
COPY src/ src/
RUN dotnet publish src/OpenBedside.${APP} -c Release -o /app --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
ARG APP
LABEL org.opencontainers.image.source="https://github.com/ozcanblkn/OpenBedside" \
      org.opencontainers.image.description="OpenBedside ${APP}: ICU device integration (synthetic data, not a medical device)" \
      org.opencontainers.image.licenses="MIT"
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://+:8080 \
    APP_DLL=OpenBedside.${APP}.dll
# Gateway: 8080 web/REST/FHIR · 5600 monitors (TCP) · 5601 ventilators (UDP) · 2575 ADT (MLLP).  Hub: 8080.
EXPOSE 8080 5600 5601/udp 2575
USER $APP_UID
# Probes: GET /health/live and /health/ready (the slim runtime image has no curl; let the orchestrator call them).
ENTRYPOINT ["sh", "-c", "exec dotnet \"$APP_DLL\""]
