#!/bin/sh
# Downloads the Ubuntu packages needed to compile libmsmttls (build-essential, libssl-dev and every dependency
# the base image lacks) and packs them into one tarball for the offline network. Run it on a machine with
# internet access and podman (or docker: ENGINE=docker). apt runs inside a throwaway ubuntu container; nothing
# is mounted, so SELinux and rootless podman need no extra options.
#
#   sh docker/offline/fetch-native-deps.sh [output-dir]       # default output-dir: docker/offline/dist
#
# Output:
#   msmttls-build-deps-ubuntu-24.04-x86_64.tar.gz          the .deb files plus a MANIFEST (versions, image digest)
#   msmttls-build-deps-ubuntu-24.04-x86_64.tar.gz.sha256   check it after the transfer: sha256sum -c
#
# The packages match the exact ubuntu image they were resolved against (MANIFEST records its digest). The
# offline build (native/msmttls/Containerfile) must use that same image; refresh both together.
set -eu

ENGINE=${ENGINE:-podman}
UBUNTU_VERSION=${UBUNTU_VERSION:-24.04}
UBUNTU_IMAGE=docker.io/library/ubuntu:$UBUNTU_VERSION
PACKAGES=${PACKAGES:-build-essential libssl-dev}
NAME=msmttls-build-deps-ubuntu-$UBUNTU_VERSION-x86_64
OUT=${1:-$(dirname "$0")/dist}

mkdir -p "$OUT"
"$ENGINE" pull "$UBUNTU_IMAGE"
DIGEST=$("$ENGINE" image inspect --format '{{index .RepoDigests 0}}' "$UBUNTU_IMAGE")

# Runs inside the container. --download-only fetches exactly what the image is missing, into /out/debs.
inner=$(cat <<'EOF'
set -e
mkdir -p /out/debs/partial
apt-get update -qq
apt-get install -y -qq --no-install-recommends --download-only -o Dir::Cache::archives=/out/debs $PACKAGES
rm -rf /out/debs/partial /out/debs/lock
{
  echo "$PACKAGES for libmsmttls, resolved against $DIGEST"
  echo "downloaded: $(date -u +%Y-%m-%dT%H:%M:%SZ)"
  echo
  for f in /out/debs/*.deb; do dpkg-deb -W --showformat='${Package} ${Version}\n' "$f"; done
} > /out/debs/MANIFEST
tar -C /out/debs --sort=name --owner=0 --group=0 --numeric-owner -cf - . | gzip -n > "/out/$NAME.tar.gz"
cd /out && sha256sum "$NAME.tar.gz" > "$NAME.tar.gz.sha256"
echo "$(ls /out/debs/*.deb | wc -l) packages, $(du -h "/out/$NAME.tar.gz" | cut -f1)"
EOF
)

ctr="msmttls-deps-$$"
trap '"$ENGINE" rm -f "$ctr" > /dev/null 2>&1 || true' EXIT
"$ENGINE" create --name "$ctr" -e PACKAGES="$PACKAGES" -e DIGEST="$DIGEST" -e NAME="$NAME" \
  "$UBUNTU_IMAGE" sh -c "$inner" > /dev/null
"$ENGINE" start -a "$ctr"
"$ENGINE" cp "$ctr:/out/$NAME.tar.gz" "$OUT/"
"$ENGINE" cp "$ctr:/out/$NAME.tar.gz.sha256" "$OUT/"
echo "Wrote $OUT/$NAME.tar.gz"
