# Builds a self-contained binary so the same artifact works both as a standalone
# container and inside the Home Assistant add-on base images, which have no .NET
# runtime of their own.

ARG DOTNET_VERSION=10.0

####################################################################################################
## Builder
####################################################################################################
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS build

# The RID rewrite below needs bash; Debian's default sh is dash.
SHELL ["/bin/bash", "-c"]

ARG TARGETARCH
ARG VERSION=0.0.0

WORKDIR /src

# Restore separately so dependency changes, not source edits, invalidate the layer.
COPY Directory.Build.props ./
COPY src/Dreame2Mqtt/Dreame2Mqtt.csproj src/Dreame2Mqtt/
RUN RID="linux-${TARGETARCH/amd64/x64}" && \
    dotnet restore src/Dreame2Mqtt/Dreame2Mqtt.csproj -r "$RID"

COPY src/ src/
RUN RID="linux-${TARGETARCH/amd64/x64}" && \
    dotnet publish src/Dreame2Mqtt/Dreame2Mqtt.csproj \
        --configuration Release \
        --runtime "$RID" \
        --self-contained true \
        --no-restore \
        -p:Version="${VERSION}" \
        -p:PublishSingleFile=false \
        -p:DebugType=none \
        --output /app

# An empty directory to copy into the runtime stage, which has no shell to mkdir with.
RUN mkdir -p /empty-data

####################################################################################################
## Runtime
####################################################################################################
# Chiseled: no shell and no package manager, just the native dependencies a
# self-contained .NET app needs. "extra" adds ICU and tzdata so log timestamps
# can honour $TZ.
FROM mcr.microsoft.com/dotnet/runtime-deps:${DOTNET_VERSION}-noble-chiseled-extra AS runtime

LABEL org.opencontainers.image.title="Dreame2Mqtt" \
      org.opencontainers.image.description="Local-network bridge between Dreame robot vacuums and Home Assistant via MQTT" \
      org.opencontainers.image.licenses="MIT"

WORKDIR /app

# Left owned by root and only read by the app; chown-ing it here would duplicate
# the entire layer.
COPY --from=build /app /app

# What was learned about each robot (model, firmware, which properties it has)
# is kept here, so a robot that is off when the bridge starts is still announced.
COPY --from=build --chown=app:app /empty-data /data

USER app

# The base image defaults ASPNETCORE_HTTP_PORTS to 8080; clear both so Kestrel
# uses only the endpoint configured from --http-port.
ENV DREAME_DATA_DIR=/data \
    DOTNET_EnableDiagnostics=0 \
    ASPNETCORE_URLS= \
    ASPNETCORE_HTTP_PORTS=

VOLUME /data

# The chiseled image has no shell and no curl, so the app probes itself. Each
# probe is a second .NET process, so it runs every two minutes rather than
# every one; with three retries that still flags a dead bridge within ten.
HEALTHCHECK --interval=120s --timeout=10s --start-period=60s --retries=3 \
    CMD ["/app/dreame2mqtt", "health"]

# Status page and JSON API. The robots are reached over UDP 54321, and a robot
# only answers a host on its own subnet, which is why host networking is required.
EXPOSE 8757

ENTRYPOINT ["/app/dreame2mqtt"]
CMD ["serve"]
