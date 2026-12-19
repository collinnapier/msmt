# syntax=docker/dockerfile:1
#
# MSMT gateway whose TLS 1.3 and .NET crypto run under the validated OpenSSL FIPS provider 3.5.9
# (FIPS 140-3, CMVP #5586). See README.md, "FIPS 140-3". x86_64 only for now.
#
#   docker build -t msmt-gateway .            # runtime image (default, last stage)
#   docker build --target test .              # all .NET tests in FIPS and non-FIPS mode
#
# Builds offline apart from NuGet packages (from your mirror) and base images. Needs, prepared beforehand
# (README.md, "Offline build"):
#   docker/offline/dist/openssl-fips-provider-<FIPS_VERSION>-x86_64.tar.gz   from docker/offline/Containerfile
#   native/msmttls/dist/libmsmttls.so                                       from native/msmttls/Containerfile,
#                                                                           which also runs the native tests
# The .NET images can be patched without rebuilding either.

ARG FIPS_VERSION=3.5.9
ARG DOTNET_TAG=10.0-noble

# The FIPS files at their final paths, copied as one layer into every stage that needs them.
# ADD unpacks the local tarball (fips.so, fipsmodule.cnf, BUILDINFO).
FROM scratch AS fips-files
ARG FIPS_VERSION
ADD docker/offline/dist/openssl-fips-provider-${FIPS_VERSION}-x86_64.tar.gz /
COPY docker/openssl-fips.cnf /etc/ssl/openssl-fips.cnf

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
COPY native/msmttls/dist/libmsmttls.so /usr/local/lib/libmsmttls.so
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
COPY native/msmttls/dist/libmsmttls.so /usr/local/lib/libmsmttls.so
RUN ldconfig
WORKDIR /app
COPY --from=publish /app ./
# Mount points owned by the app user, so named volumes inherit that ownership.
RUN mkdir -p /certs /data && chown "$APP_UID" /certs /data
EXPOSE 8080 5001 5002
ENV Gateway__RequireFips=true
USER $APP_UID
ENTRYPOINT ["dotnet", "Msmt.Gateway.dll"]
