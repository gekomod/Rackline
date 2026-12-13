# Rackline Server — container image.
#   docker build -t rackline-server -f packaging/docker/Dockerfile artifacts/server/linux-x64
#   docker run -d --name rackline -p 8743:8743 -v rackline-data:/var/lib/rackline -v rackline-keys:/etc/rackline rackline-server
# Keep the two volumes apart and back them up separately: data without keys cannot be opened.
FROM debian:12-slim

RUN apt-get update \
 && apt-get install -y --no-install-recommends ca-certificates libicu72 iputils-ping \
 && rm -rf /var/lib/apt/lists/* \
 && groupadd --system rackline \
 && useradd --system --gid rackline --home-dir /var/lib/rackline --no-create-home --shell /usr/sbin/nologin rackline \
 && install -d -m 0750 -o rackline -g rackline /var/lib/rackline \
 && install -d -m 0700 -o rackline -g rackline /etc/rackline

COPY --chmod=0755 rackline-server /opt/rackline-server/rackline-server
RUN ln -s /opt/rackline-server/rackline-server /usr/local/bin/rackline-server

ENV RACKLINE_DATA=/var/lib/rackline \
    RACKLINE_KEYS=/etc/rackline \
    DOTNET_BUNDLE_EXTRACT_BASE_DIR=/var/lib/rackline/.net

USER rackline
WORKDIR /var/lib/rackline
VOLUME ["/var/lib/rackline", "/etc/rackline"]
EXPOSE 8743 514/udp 162/udp 2055/udp 6343/udp
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s CMD ["/opt/rackline-server/rackline-server", "health"]
ENTRYPOINT ["/opt/rackline-server/rackline-server"]
