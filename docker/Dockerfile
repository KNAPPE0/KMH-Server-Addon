# syntax=docker/dockerfile:1
# Colony Nexus server: the verified linux-x64 release package of the Colony Nexus server addon. RimWorld Together is
# not in the image (CC BY-NC-ND 4.0): the setup wizard downloads its official server at first start and checks it.
# Build context: the repository root, with the verified release files in dist/ (see .github/workflows).
ARG DOTNET_DEPS=mcr.microsoft.com/dotnet/runtime-deps:10.0-noble
FROM ${DOTNET_DEPS}

ARG CN_VERSION=1.4.0
ARG CN_BUILD=rel-293
ARG CN_REVISION=unknown
ARG CN_CREATED=unknown
ARG CN_PACKAGE_SHA256

LABEL org.opencontainers.image.title="Colony Nexus Server" \
      org.opencontainers.image.description="RimWorld Together server with the Colony Nexus server addon. Private by default: no public listing or telemetry unless you turn them on; registers privately with Colony Nexus Global so players can sign in with Steam." \
      org.opencontainers.image.url="https://github.com/KNAPPE0/KMH-Server-Addon" \
      org.opencontainers.image.source="https://github.com/KNAPPE0/KMH-Server-Addon" \
      org.opencontainers.image.documentation="https://github.com/KNAPPE0/KMH-Server-Addon/blob/Production/DOCKER.md" \
      org.opencontainers.image.version="${CN_VERSION}-${CN_BUILD}" \
      org.opencontainers.image.revision="${CN_REVISION}" \
      org.opencontainers.image.created="${CN_CREATED}" \
      org.opencontainers.image.licenses="LicenseRef-KMH-Proprietary" \
      org.opencontainers.image.authors="KNAPPE0 & Esa - World Splice Studios" \
      games.knappe0.colonynexus.package-sha256="${CN_PACKAGE_SHA256}"

# tini forwards the stop signal and reaps the relaunched server; unzip and jq serve setup; curl and xz-utils fetch the media tools.
RUN apt-get update \
 && apt-get install -y --no-install-recommends tini unzip jq curl xz-utils ca-certificates \
 && rm -rf /var/lib/apt/lists/* \
 && groupadd --gid 10001 colonynexus \
 && useradd --uid 10001 --gid 10001 --home-dir /data --no-create-home --shell /usr/sbin/nologin colonynexus \
 && mkdir -p /data /opt/colony-nexus /usr/share/doc/colony-nexus \
 && chown 10001:10001 /data

COPY --chmod=0644 dist/KMH-ColonyNexus-ServerAddon-v${CN_VERSION}-linux-x64-selfcontained.zip dist/SHA256SUMS /opt/colony-nexus/
COPY --chmod=0755 dist/colony-nexus-setup.sh /opt/colony-nexus/colony-nexus-setup.sh
COPY --chmod=0755 docker/colony-nexus /usr/local/bin/colony-nexus
COPY --chmod=0644 DOCKER.md /usr/share/doc/colony-nexus/

# The package must be the released one: listed in SHA256SUMS, and the one the bundled setup script pins. The licence,
# notices and policies the image carries are the package's own.
RUN cd /opt/colony-nexus \
 && pkg="KMH-ColonyNexus-ServerAddon-v${CN_VERSION}-linux-x64-selfcontained.zip" \
 && grep " \*${pkg}\$" SHA256SUMS | sha256sum -c - \
 && grep -q "^PACKAGE_SHA256='$(sha256sum "${pkg}" | cut -d' ' -f1)'\$" colony-nexus-setup.sh \
 && [ "$(sha256sum "${pkg}" | cut -d' ' -f1)" = "${CN_PACKAGE_SHA256}" ] \
 && unzip -q -o -j "${pkg}" PRIVACY.md SECURITY.md LICENSE REUSE-MANIFEST.md THIRD-PARTY-NOTICES.txt -d /usr/share/doc/colony-nexus \
 && chmod 0644 /usr/share/doc/colony-nexus/* \
 && printf '%s\n' "${CN_VERSION}+${CN_BUILD}" > /opt/colony-nexus/VERSION

# Supervised: 'kmh restart' exits 42 and the container's restart policy starts it again.
ENV KMH_DATA_DIR=/data \
    KMH_SUPERVISED=1 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1

USER 10001:10001
WORKDIR /data
VOLUME ["/data"]
# Game (RimWorld Together) and the Colony Nexus API; both TCP. Map each to the same port number on the host.
EXPOSE 25555/tcp 5099/tcp
# The add-on saves on SIGINT, as the systemd unit setup writes uses.
STOPSIGNAL SIGINT
HEALTHCHECK --interval=30s --timeout=10s --start-period=15m --retries=3 CMD ["colony-nexus", "health"]
ENTRYPOINT ["/usr/bin/tini", "-g", "--", "/usr/local/bin/colony-nexus"]
CMD ["serve"]
