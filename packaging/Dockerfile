# syntax=docker/dockerfile:1
# SPDX-License-Identifier: MIT
# Container der Setzerei (Ubuntu 24.04, ohne root). Bauen im Hauptordner des Repos, Submodul ausgecheckt:
#   docker build -f packaging/Dockerfile --build-arg REVISION=$(git rev-parse HEAD) -t setzerei .
# Der Bau läuft immer auf der Architektur des Rechners und übersetzt für das Ziel (linux/amd64, linux/arm64).

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
ARG TARGETARCH
ARG REVISION=
ENV DOTNET_NOLOGO=true DOTNET_CLI_TELEMETRY_OPTOUT=true
WORKDIR /src
COPY . .
# Als Ordner statt als eine Datei: Im Container muss dann nichts entpackt werden, das Dateisystem darf schreibgeschützt sein.
RUN case "$TARGETARCH" in amd64) rid=linux-x64 ;; arm64) rid=linux-arm64 ;; *) echo "Architektur $TARGETARCH wird nicht unterstützt" >&2; exit 1 ;; esac \
 && dotnet publish src/Setzerei -c Release -r "$rid" --self-contained -p:SourceRevisionId="$REVISION" -o /app \
 && mkdir -p /daten

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0-noble
# fontconfig: Skia sucht darüber Schriften. Weitere Schriften (z. B. für Chinesisch) als Volume unter /usr/local/share/fonts einbinden.
RUN apt-get update && apt-get install -y --no-install-recommends fontconfig && rm -rf /var/lib/apt/lists/*
LABEL org.opencontainers.image.title="Setzerei" \
      org.opencontainers.image.description="Label print server for Plakette" \
      org.opencontainers.image.source="https://github.com/ict-baden/setzerei" \
      org.opencontainers.image.vendor="ICT Baden GmbH" \
      org.opencontainers.image.licenses="MIT"
COPY --from=build /app /opt/ictbaden/setzerei
# Konto „app“ (1654) aus dem Basisabbild; ein neues Volume übernimmt den Besitzer dieses Ordners.
COPY --from=build --chown=1654:1654 --chmod=0700 /daten /var/lib/ictbaden/setzerei
ENV SETZEREI_DATA=/var/lib/ictbaden/setzerei \
    SETZEREI_URLS=http://*:9320 \
    SETZEREI_LOG_FILE=false
USER 1654:1654
WORKDIR /opt/ictbaden/setzerei
VOLUME /var/lib/ictbaden/setzerei
EXPOSE 9320
# Ohne curl im Abbild: bash spricht HTTP selbst. Wer SETZEREI_URLS auf HTTPS oder einen anderen Port stellt, setzt eine eigene Prüfung.
HEALTHCHECK --interval=30s --timeout=5s --start-period=60s CMD ["bash", "-c", "exec 3<>/dev/tcp/127.0.0.1/9320 && printf 'GET /health/ready HTTP/1.0\\r\\nHost: localhost\\r\\n\\r\\n' >&3 && read -r _ status _ <&3 && [ \"$status\" = 200 ]"]
ENTRYPOINT ["./setzerei"]
