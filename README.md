# MSMT ACP-128 Gateway (example)

An example .NET 10 solution showing a back-end server exchanging ACP-128 military messages with another system
over **MSMT v1.2** (Mercury Secure Message Transport, MITRE ICD v1.2: TLS 1.3 with a thin message-framing layer).

The gateway plays both MSMT roles at once:

- **MSMT client:** an outbox loop picks queued messages out of its SQLite database and sends them to a peer.
- **MSMT server:** an MSMT listener receives messages from peers and stores them in the same database.

Run two copies (Node A and Node B) and they message each other.

## Layout

| Path | What it is |
|------|------------|
| `src/Msmt.Core/` | MSMT protocol library, based on [Blue-Heighliner/Msmt](https://github.com/Blue-Heighliner/Msmt) (MIT, renamed `Msmt.Core`) with its TLS engine replaced by OpenSSL. See [LICENSE-THIRD-PARTY.md](LICENSE-THIRD-PARTY.md). `Docs/ICD.md` is a transcription of the MSMT ICD v1.2. |
| `native/msmttls/` | `libmsmttls`: the small C library through which `Msmt.Core` runs TLS 1.3 in OpenSSL (ICD settings, certificate and CRL checks, KeyUpdate rekeying), with its own tests. |
| `src/Msmt.Gateway/` | The example gateway: ASP.NET Core minimal API + background services + EF Core SQLite. |
| `Dockerfile`, `docker/`, `docker-compose.yml` | FIPS image (validated OpenSSL FIPS provider), test stage, two-node demo. |
| `tests/Msmt.Core.Tests/` | The library's test suite (upstream tests plus OpenSSL handshake, CRL and FIPS tests). |
| `tests/Msmt.Gateway.Tests/` | Gateway unit tests and two-node end-to-end tests for every mode. |
| `docs/superpowers/` | Design spec and implementation plan. |

Gateway internals (`src/Msmt.Gateway/`):

| Piece | Role |
|-------|------|
| `Transport/MessageModeTransport.cs` | MSMT message mode (fresh TLS connection per message), or message mode with rekeying when `RekeyLimit > 1`. |
| `Transport/SessionModeTransport.cs` | MSMT session mode: one outgoing session per peer, reopened when it ends. |
| `Outbox/OutboxProcessor.cs` + `OutboxSender.cs` | Sends due `OutboundMessages` rows, records Sent / Failed / retry. |
| `Inbound/InboundStore.cs` | Allow-lists senders, stores the message, then lets the transport acknowledge it. |
| `Api/*.cs` | HTTP endpoints for queuing and viewing messages (a stand-in for "another system writes to the database"). |

## Quick start

MSMT TLS runs in OpenSSL through `libmsmttls`, so the gateway runs in the Linux container (Docker Desktop
works on Windows). You don't need a local .NET SDK.

```sh
docker compose up --build      # builds the FIPS image (first do the steps in "Offline build"), generates demo certificates + CRL, starts node-a and node-b
docker compose down -v         # stop and delete containers, certificates and databases
```

Then open the **message console** for each node in a browser:
**http://localhost:6001/** (Node A) and **http://localhost:6002/** (Node B).

- Write a message on the left: choose the peer and precedence (R/P/O/Z/Y), and fill in originator,
  addressee, date-time group, subject and text. The box under the form shows the exact ACP-128 text that
  goes on the wire; choose **Edit raw text** to type it yourself.
- **Send message** queues it. Under **Traffic › Sent** you can watch it go from `Pending` to `Sent`, or to
  `Failed` (with the error and a **Retry** button).
- **Traffic › Received** lists what peers delivered, with the sender's certificate and the full text.
  Both lists refresh every 2 seconds.
- **Check peers** runs the reachability check against each configured peer.

The same actions are available from the HTTP API. To queue a message on Node A for Node B (PowerShell):

```powershell
$body = @{
  destination    = "node-b"
  precedence     = "Immediate"           # Routine | Priority | Immediate | Flash | FlashOverride
  classification = "UNCLAS"
  originator     = "NODE A"
  dtg            = "161200Z DEC 26"
  body           = "ZNR UUUUU`nRR NODEB`nDE NODEA 001 3501200`nZNR UUUUU`nO 161200Z DEC 26`nFM NODE A`nTO NODE B`nBT`nUNCLAS`nSUBJ: TEST`nBT`n#0001`nNNNN"
} | ConvertTo-Json
Invoke-RestMethod http://localhost:6001/messages -Method Post -ContentType application/json -Body $body
```

or with curl:

```sh
curl -X POST http://localhost:6001/messages -H "Content-Type: application/json" \
  -d '{"destination":"node-b","precedence":"Flash","body":"ZNR UUUUU\nRR NODEB\n...\nNNNN"}'
```

Then look at both sides:

```sh
curl http://localhost:6001/messages/outbound     # status Sent once Node B acknowledged it
curl http://localhost:6002/messages/inbound      # the stored message, senderSubject CN=node-a
curl http://localhost:6001/health                # node, mode, MSMT port, peer reachability
```

The OpenAPI document (`/openapi/v1.json`) is served in the `Development` environment only.

### HTTP API

| Endpoint | |
|----------|--|
| `POST /messages` | Queue `{ destination, precedence, classification?, originator?, dtg?, body }`. 400 for an unknown destination, empty body, or body over the MSMT payload limit (16 MiB − 1). |
| `GET /messages/outbound[?status=Pending\|Sending\|Sent\|Failed]` | Newest 100 outbound rows. |
| `GET /messages/outbound/{id}` | One outbound row. |
| `POST /messages/outbound/{id}/retry` | Re-queue a `Failed` row (409 otherwise). |
| `GET /messages/inbound` | Newest 100 received messages. |
| `GET /health` | Node, mode, listener port and per-peer status (contacts each peer). |
| `GET /node` | Node, mode and configured peer names (configuration only, no network calls). |
| `GET /` | The message console page. |

## Modes

One MSMT mode is used by the whole system: a node's listener and sender both use `Gateway:Mode`, and **all
nodes must be configured alike**. The library's session listener refuses message-mode clients and the reverse.

| Mode | Config |
|------|--------|
| Message | `Gateway:Mode=Message`, `Gateway:RekeyLimit=1` (default) |
| Message with rekeying | `Gateway:Mode=Message`, `Gateway:RekeyLimit=5` (any value > 1; **same on both nodes**, the accepting side closes after its own limit) |
| Session | `Gateway:Mode=Session` (`Gateway:Session:Lifetime` / `MaximumLifetime`, default 10 min) |

To switch, add the same settings to both nodes' `environment:` in `docker-compose.yml`, for example
`Gateway__Mode: Session`, then run `docker compose up -d`.

## Delivery semantics

- **The wire payload is the ACP-128 message text in UTF-8, nothing else.** Precedence, classification,
  originator and DTG are stored locally. They are not sent.
- **Precedence sets MSMT queue priority and DSCP marking** (`Gateway:PrecedenceMap`): FlashOverride 4/46,
  Flash 3/46, Immediate 2/34, Priority 1/26, Routine 0/0.
- **At-least-once.** An outbound row is `Sent` only after the receiving application **accepts** it. A receiver
  stores a message before accepting it.
- **A Reject (NACK) is final.** The row becomes `Failed` without retries; `POST .../retry` re-queues it by hand.
- **No answer means retry.** Timeouts, connection failures and a receiver that couldn't write to its database
  all count. The receiver doesn't answer in that last case: in session mode it closes the session; in
  message mode the sender's response timeout fires. The row goes back to `Pending` with exponential backoff
  (`RetryBaseDelay` × 2ⁿ, capped at `RetryMaxDelay`) until `MaxAttempts`.
- **Duplicates.** A retry after a lost acknowledgement can deliver a message twice. The receiver recognises
  an identical body from the same sender within `DuplicateWindow` (24 h) and accepts it without storing it again.
- Rows interrupted mid-send by a crash are re-queued at startup.

## Offline build

The image build downloads nothing except NuGet packages (point `dotnet restore` at your mirror) and the base
images. The FIPS provider and the build tools for `libmsmttls` are fetched once on a machine with internet
access, then carried across as tarballs.

**1. On the internet-connected machine (podman):**

```sh
podman build -f docker/offline/Containerfile -o docker/offline/dist docker/offline   # FIPS provider
sh docker/offline/fetch-native-deps.sh                                              # .deb packages for libmsmttls
```

Copy `docker/offline/dist/` into the same place in the offline checkout, then check it with
`sha256sum -c docker/offline/dist/*.sha256`.

| Tarball | Contents | Rebuild when |
| --- | --- | --- |
| `openssl-fips-provider-3.5.9-x86_64.tar.gz` (~1 MB) | `fips.so`, `fipsmodule.cnf`, `BUILDINFO` | the FIPS provider version changes |
| `msmttls-build-deps-ubuntu-24.04-x86_64.tar.gz` (~80 MB) | `.deb` files for `build-essential`, `libssl-dev` and their dependencies, plus a `MANIFEST` | you import a newer `ubuntu:24.04` |

**2. On the offline PC, build `libmsmttls`** in an Ubuntu 24.04 container. This installs the packages, compiles,
runs the native tests in FIPS and default mode, and writes `native/msmttls/dist/libmsmttls.so`:

```sh
docker build -f native/msmttls/Containerfile -o native/msmttls/dist .     # or podman build
```

Run it again whenever `native/msmttls/` changes.

**3. Build the gateway image** as usual (`docker compose up --build` or `docker build -t msmt-gateway .`). It
unpacks the FIPS tarball and copies in `libmsmttls.so` onto the stock .NET images.

The offline registry needs `docker.io/library/ubuntu:24.04` and the `mcr.microsoft.com/dotnet/sdk` and
`aspnet` `10.0-noble` images. The `.deb` files match the exact `ubuntu:24.04` image they were resolved against
(its digest is in `MANIFEST`). If you import a newer one, fetch the packages again; otherwise `dpkg` stops on a
version mismatch (for example `libc6-dev` needs the matching `libc6`). Everything (FIPS build, native build,
.NET images) is Ubuntu 24.04. `libmsmttls` only needs `libssl.so.3` and glibc, so patched .NET images keep
working without redoing steps 1 or 2.

## FIPS 140-3

All cryptography in the container runs in OpenSSL with the **validated OpenSSL FIPS provider 3.5.9
(FIPS 140-3, CMVP certificate #5586)** active and `default_properties = fips=yes`. That covers MSMT's TLS 1.3
(via `libmsmttls`) and .NET's own X.509, RSA, SHA-256 and random numbers, which .NET performs through the
system OpenSSL on Linux.

- **How the module is built:** exactly as its security policy prescribes, once, separately from the image.
  [docker/offline/Containerfile](docker/offline/Containerfile) downloads `openssl-3.5.9.tar.gz` (SHA-256
  pinned), runs `./Configure enable-fips && make && make install_fips`, generates `fipsmodule.cnf` with that
  build's own `fipsinstall -self_test_onload` (so the self-tests run each time the module loads on any host),
  and exports both as a tarball (see [Offline build](#offline-build)). The main `Dockerfile` unpacks it onto
  the stock .NET image, so there is no custom FIPS base image to maintain.
- **How it's enforced:** [docker/openssl-fips.cnf](docker/openssl-fips.cnf) loads only the `fips` and `base`
  providers. The image build fails unless the FIPS provider is active. The gateway refuses to start when
  `Gateway:RequireFips` is true (the image default) and FIPS isn't active. `/node`, `/health` and the console
  header show `fips` and the OpenSSL version.
- **Not BouncyCastle:** Bouncy Castle's only .NET FIPS module (BC-FNA 1.0.2, #4416) is FIPS 140-2, Historical,
  and validated on .NET Framework only. Its .NET FIPS 140-3 edition isn't released yet.

**Compliance notes for the requirement owner:**

- **ChaCha20-Poly1305 isn't FIPS-approved.** Under FIPS the ClientHello offers only `TLS_AES_256_GCM_SHA384`,
  a deviation from ICD §5.3.2's two-suite list. Without the FIPS configuration the same code offers ChaCha20
  first, in ICD order (both behaviours are tested).
- **Operating environment.** The provider runs under Ubuntu 24.04's own OpenSSL library (3.0.13). That relies
  on OpenSSL's statement (README-FIPS.md in the 3.5.9 release) that a validated provider may be used with an
  OpenSSL library from any supported release from 3.0 onwards. Check Ubuntu 24.04 against the tested operating
  environments in the [#5586 security policy](https://csrc.nist.gov/projects/cryptographic-module-validation-program/certificate/5586).
- **Key exchange.** Groups are pinned to P-256/P-384/P-521, and signatures to RSA-PSS (SHA-256/384/512).

## Security notes

- **Only configured peers can deliver messages.** An inbound message is accepted only if the sender's verified
  certificate subject equals some `Gateway:Peers:*:ExpectedSubject`. Any other sender is Rejected and logged,
  even if the CA signed its certificate.
- **Revocation (ICD §5.3.1).** Set `Gateway:Certificate:CrlPem` to one or more CRL files. Every certificate
  in a peer's chain must then be covered by a current CRL from its issuer; a revoked, CRL-less or
  expired-CRL peer fails the handshake. With no CRLs configured, revocation isn't checked and the gateway
  logs a warning at startup. Checks are offline only (no OCSP). CRL files are read at startup, so restart a
  node after publishing a new CRL. `generate-certs` writes a one-year `ca.crl.pem` and accepts `--revoke <node>`
  for testing.
- **Host names.** In the compose demo, peers address each other as `node-a`/`node-b`. The certificates carry
  those names, and SNI is required and checked. Real deployments should use fully qualified DNS names
  (ICD §5.3.4). Name matching is OpenSSL's: the CN is used only when a certificate has no DNS SAN, and
  wildcards match one left-most label.
- **Outgoing peer identity.** In session mode the gateway checks that the peer presents `ExpectedSubject`
  before sending. In message mode the peer is identified by the TLS chain plus the `ServerName` check, so
  give each node its own host name in its certificate.
- **Intermediate CAs.** Nodes present only their own certificate. Put any intermediate CA certificates
  peers need into the trusted-CA bundle (`Gateway:Certificate:CaPem`).
- **`MsmtCredentials.FromStore`** relies on .NET's Linux certificate store, which can't derive trusted
  authorities from intermediate stores. Use PEM files.
- **Demo-only material.** The certificates are for demos and their private keys are unencrypted. The HTTP
  API has no authentication. It binds to `localhost` only and accepts only `localhost`/`127.0.0.1` Host
  headers (`AllowedHosts`). Put authentication (API key, JWT or mTLS) in front of it before exposing it.

## Tests

```sh
docker build --target test .
```

The native `libmsmttls` tests run when the library is built (see [Offline build](#offline-build)). The test
stage runs the whole .NET suite twice, against that build: once with the FIPS
configuration (`MSMT_TEST_EXPECT_FIPS=1`) and once with OpenSSL's default provider (`MSMT_TEST_EXPECT_FIPS=0`).
Tests that only make sense in one mode, such as RSA-1024 rejection or ChaCha20-first ordering, are reported as
skipped in the other. `Msmt.Gateway.Tests` starts real MSMT listeners on free loopback ports and covers message,
message-with-rekeying and session modes end to end.
