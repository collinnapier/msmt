# syntax=docker/dockerfile:1
#
# MSMT gateway whose TLS 1.3 and .NET crypto run under the validated OpenSSL FIPS provider 3.1.2
# (FIPS 140-3, CMVP #4985). See README.md, "FIPS 140-3". x86_64 only for now.
#
#   docker build -t msmt-gateway .            # runtime image (default, last stage)
#   docker build --target test .              # native tests, then all .NET tests in FIPS and non-FIPS mode

ARG FIPS_VERSION=3.1.2
ARG FIPS_SHA256=a0ce69b8b97ea6a35b96875235aa453b966ba3cba8af2de23657d8b6767d6539
ARG DOTNET_TAG=10.0-resolute
ARG UBUNTU_TAG=26.04

# The validated FIPS provider, built from the exact release tarball as its security policy prescribes.
FROM ubuntu:${UBUNTU_TAG} AS fips
ARG FIPS_VERSION
ARG FIPS_SHA256
RUN apt-get update \
 && apt-get install -y --no-install-recommends build-essential perl curl ca-certificates \
 && rm -rf /var/lib/apt/lists/*
WORKDIR /src
RUN curl -fsSLO "https://github.com/openssl/openssl/releases/download/openssl-${FIPS_VERSION}/openssl-${FIPS_VERSION}.tar.gz" \
 && echo "${FIPS_SHA256}  openssl-${FIPS_VERSION}.tar.gz" | sha256sum -c - \
 && tar xzf "openssl-${FIPS_VERSION}.tar.gz"
WORKDIR /src/openssl-${FIPS_VERSION}
RUN ./Configure enable-fips > /dev/null \
 && make -j"$(nproc)" > /dev/null \
 && make install_fips > /dev/null
# -self_test_onload leaves out the install-status, so the config is valid on every host the image runs on;
# the module's self-tests run each time it loads.
RUN mkdir -p /out \
 && cp /usr/local/lib64/ossl-modules/fips.so /out/fips.so \
 && LD_LIBRARY_PATH="$PWD" ./apps/openssl fipsinstall -module /out/fips.so -out /out/fipsmodule.cnf -self_test_onload

# The FIPS files at their final paths, copied as one layer into every stage that needs them.
FROM scratch AS fips-files
COPY --from=fips /out/fips.so /usr/lib/x86_64-linux-gnu/ossl-modules/fips.so
COPY --from=fips /out/fipsmodule.cnf /etc/ssl/fipsmodule.cnf
COPY docker/openssl-fips.cnf /etc/ssl/openssl-fips.cnf

# libmsmttls.
FROM ubuntu:${UBUNTU_TAG} AS native
RUN apt-get update \
 && apt-get install -y --no-install-recommends build-essential libssl-dev \
 && rm -rf /var/lib/apt/lists/*
WORKDIR /src
COPY native/msmttls/ ./
RUN make

# Native tests in both modes: FIPS (AES-256-GCM only) and the distro default (ICD order, ChaCha20 first).
FROM native AS native-test
COPY --from=fips-files / /
RUN OPENSSL_CONF=/etc/ssl/openssl-fips.cnf make test \
 && make test \
 && touch /native-tests-passed

# Whole solution including tests. Restore from project files first so source edits keep the package layer.
FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_TAG} AS build
WORKDIR /repo
COPY Msmt.slnx .editorconfig ./
COPY src/Msmt.Core/Msmt.Core.csproj src/Msmt.Core/
COPY src/Msmt.Gateway/Msmt.Gateway.csproj src/Msmt.Gateway/
COPY tests/Msmt.Core.Tests/Msmt.Core.Tests.csproj tests/Msmt.Core.Tests/
COPY tests/Msmt.Gateway.Tests/Msmt.Gateway.Tests.csproj tests/Msmt.Gateway.Tests/
RUN dotnet restore Msmt.slnx
COPY src/ src/
COPY tests/ tests/
RUN dotnet build Msmt.slnx -c Release --no-restore

# The gateway alone, for the runtime image.
FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_TAG} AS publish
WORKDIR /repo
COPY .editorconfig ./
COPY src/Msmt.Core/Msmt.Core.csproj src/Msmt.Core/
COPY src/Msmt.Gateway/Msmt.Gateway.csproj src/Msmt.Gateway/
RUN dotnet restore src/Msmt.Gateway/Msmt.Gateway.csproj
COPY src/ src/
RUN dotnet publish src/Msmt.Gateway/Msmt.Gateway.csproj -c Release --no-restore -o /app

FROM build AS test
COPY --from=fips-files / /
COPY --from=native /src/libmsmttls.so /usr/local/lib/libmsmttls.so
COPY --from=native-test /native-tests-passed /tmp/
RUN ldconfig
RUN echo "=== FIPS pass ===" \
 && OPENSSL_CONF=/etc/ssl/openssl-fips.cnf MSMT_TEST_EXPECT_FIPS=1 dotnet test Msmt.slnx -c Release --no-build \
 && echo "=== non-FIPS pass ===" \
 && MSMT_TEST_EXPECT_FIPS=0 dotnet test Msmt.slnx -c Release --no-build

# ASP.NET with only the FIPS and base providers; the build fails unless the FIPS provider is active.
FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_TAG} AS runtime
COPY --from=fips-files / /
ENV OPENSSL_CONF=/etc/ssl/openssl-fips.cnf
RUN openssl list -providers -verbose | grep -A3 "^  fips" | grep -q "status: active" \
 && ! openssl list -providers | grep -q "^  default"
COPY --from=native /src/libmsmttls.so /usr/local/lib/libmsmttls.so
RUN ldconfig
WORKDIR /app
COPY --from=publish /app ./
# Mount points owned by the app user, so named volumes inherit that ownership.
RUN mkdir -p /certs /data && chown "$APP_UID" /certs /data
EXPOSE 8080 5001 5002
ENV Gateway__RequireFips=true
USER $APP_UID
ENTRYPOINT ["dotnet", "Msmt.Gateway.dll"]
