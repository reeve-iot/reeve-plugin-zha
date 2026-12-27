# syntax=docker/dockerfile:1@sha256:572cebbc2b15e6f84c077742952674889cb63cd5e9b80abdffcbe587b6f19183

FROM mcr.microsoft.com/dotnet/sdk:11.0@sha256:2794448a07118a6eaf00f29ab5d2bf44928517ce5ff86505a63a69230374f599 AS dotnet-build
WORKDIR /src

COPY nuget.config Directory.Build.props Directory.Build.targets ./
COPY tools/third-party-notices/ThirdPartyNotices.targets tools/third-party-notices/WriteThirdPartyNotices.cs tools/third-party-notices/
COPY tools/third-party-notices/licenses/ tools/third-party-notices/licenses/
COPY src/Reeve.Adapters.Zha/ src/Reeve.Adapters.Zha/
COPY src/Reeve.Adapters.Zha.Contracts/ src/Reeve.Adapters.Zha.Contracts/

WORKDIR /src/src/Reeve.Adapters.Zha
RUN dotnet publish "Reeve.Adapters.Zha.csproj" -c Release -o /app/publish /p:UseAppHost=false

FROM rust:1.100.1-alpine3.24@sha256:8dff9d92dbf2ec89a5f1dca2cc9f1e8fff245268023e8697a1c219c5c175f31d AS radio-build
RUN apk add --no-cache musl-dev python3
WORKDIR /src
COPY src/zigbee-radio/ ./
RUN cargo build --release --locked && mkdir -p /opt/zigbee-radio && cp target/release/zigbee-radio /opt/zigbee-radio/
COPY tools/third-party-notices/cargo-notices.py /tmp/cargo-notices.py
RUN python3 /tmp/cargo-notices.py Cargo.toml "$(rustc -vV | sed -n 's/^host: //p')" /opt/zigbee-radio/THIRD-PARTY-NOTICES.md && \
    cp "$(rustc --print sysroot)/share/doc/rust/COPYRIGHT-library.html" /opt/zigbee-radio/RUST-STANDARD-LIBRARY.html

FROM mcr.microsoft.com/dotnet/aspnet:11.0-alpine3.24@sha256:d39b72ad1534fa0faf52b488bffb0762df7ba269d120f0338713d4dda2a41bf5 AS runtime

LABEL org.opencontainers.image.licenses="MIT" \
      org.opencontainers.image.source="https://github.com/reeve-iot/reeve-plugin-zha"

COPY LICENSE /usr/share/licenses/reeve/LICENSE

RUN --mount=type=bind,source=tools/third-party-notices/os-packages.sh,target=/tmp/os-packages.sh \
    --mount=type=bind,source=tools/third-party-notices/alpine-licenses,target=/tmp/alpine-licenses \
    --mount=type=bind,source=tools/third-party-notices/alpine-packages,target=/tmp/alpine-packages \
    apk add --no-cache ca-certificates tini tzdata && \
    mkdir -p /var/lib/zha && \
    OS_PACKAGES_ALPINE_LICENSES=/tmp/alpine-licenses OS_PACKAGES_ALPINE_PACKAGES=/tmp/alpine-packages \
        sh /tmp/os-packages.sh /usr/share/doc/reeve/OS-PACKAGES.md

WORKDIR /app
COPY --from=dotnet-build /app/publish .
COPY --from=radio-build /opt/zigbee-radio /opt/zigbee-radio
RUN printf '\n## Operating system packages\n\nThe operating system packages of this image, with their licences and the written offer for their source code, are listed in `/usr/share/doc/reeve/OS-PACKAGES.md`. The notices of `zigbee-radio` are in `/opt/zigbee-radio`.\n' >> /app/THIRD-PARTY-NOTICES.md

ARG VERSION=0.0.0-dev
ENV REEVE_APP_VERSION=$VERSION

ENTRYPOINT ["/sbin/tini", "--", "dotnet", "Reeve.Adapters.Zha.dll"]
