# syntax=docker/dockerfile:1

# The build runs on the machine's own processor and cross-compiles, which is much faster than emulation.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /source

# Restore first: this layer is only rebuilt when a package changes.
COPY Directory.Build.props Directory.Packages.props ./
COPY src/EMailCP.Core/EMailCP.Core.csproj src/EMailCP.Core/
COPY src/EMailCP.Web/EMailCP.Web.csproj src/EMailCP.Web/
RUN dotnet restore src/EMailCP.Web -a $TARGETARCH

COPY src/ src/
RUN dotnet publish src/EMailCP.Web -c Release -a $TARGETARCH --no-restore --self-contained false -o /app \
    && mkdir /data

# The regular image instead of chiseled: hosts such as Bunny.net only offer a web console, which needs a shell.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble
WORKDIR /app
COPY --from=build /app .
COPY --from=build --chown=$APP_UID:$APP_UID --chmod=700 /data /data

ENV App__DataPath=/data \
    ASPNETCORE_HTTP_PORTS=8080 \
    PATH=/app:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin:/usr/share/dotnet
EXPOSE 8080
VOLUME /data
USER $APP_UID
HEALTHCHECK --interval=30s --timeout=10s --start-period=30s CMD ["emailcp", "healthcheck"]
ENTRYPOINT ["emailcp"]
