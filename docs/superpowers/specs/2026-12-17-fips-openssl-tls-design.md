# FIPS-compliant MSMT TLS via OpenSSL — Design

Date: 2026-12-17 (revised 2026-12-18 after builder check and feasibility spike)
Status: Draft for approval
Branch: `feat/fips-openssl` (from `feat/msmt-gateway`)

## Intent

The MSMT solution must run FIPS 140-3 compliant on .NET 10. BouncyCastle's only .NET FIPS module
(BC-FNA 1.0.2, cert #4416) is FIPS 140-2, Historical, and validated only on .NET Framework 4.5.2; the
.NET Core FIPS 140-3 edition (BC-FNA 2.0.0) is unreleased. So BouncyCastle is removed and MSMT's TLS 1.3
is done by OpenSSL running a **validated OpenSSL FIPS provider**, inside a Linux container.

## Goals

- All MSMT TLS (handshake, record protection, certificate verification, TLS 1.3 KeyUpdate rekeying) and
  all other .NET crypto in the process executes in OpenSSL with the FIPS provider active and
  `default_properties = fips=yes`.
- Keep every MSMT mode: Message, Message-with-Rekeying (TLS 1.3 KeyUpdate between messages), Session.
- Keep the library's public API; the only addition is optional CRLs on `MsmtCredentials` and a public
  `MsmtFips` status class.
- Offline certificate revocation checking from operator-supplied CRL files (ICD §5.3.1).
- Refuse to run when FIPS is required but the FIPS provider is not active.
- Container image + docker compose for the two-node demo; tests run in a container.

## Non-goals

- Windows/macOS execution of MSMT TLS (user decision: containers only).
- Keeping BouncyCastle as an alternative engine (user decision: removed entirely).
- arm64 images (x86_64 only for now; the Dockerfile must not preclude adding arm64 later).
- Obtaining a FIPS certificate for this product; we *use* a validated module per its security policy.
- OCSP / online CRL fetching (user decision: CRL files only).
- Sending intermediate CA certificates in the handshake (today only the leaf is sent; unchanged).

## Anti-goals

- Building OpenSSL's FIPS provider from any source other than the exact validated release tarball, or
  patching it (forbidden by OpenSSL's FIPS rules). Build flags are allowed; source changes are not.
- Reaching into .NET `SslStream` internals (private fields) to get an OpenSSL handle.
- A silent non-FIPS fallback in the shipped image.

## Constraints and facts (verified 2026-12-17/18)

- OpenSSL validated FIPS providers: **3.1.2 — FIPS 140-3, cert #4985, Active to 2030-03-10**;
  3.5.9 — FIPS 140-3, cert #5586. 3.0.x providers (140-2, #4282) are Historical.
  Tarball `openssl-3.1.2.tar.gz` SHA-256
  `a0ce69b8b97ea6a35b96875235aa453b966ba3cba8af2de23657d8b6767d6539` (identical on github.com/openssl and
  openssl.org).
- OpenSSL policy: other OpenSSL releases MAY load a validated provider ("build OpenSSL 3.5 and use the
  OpenSSL 3.1.2 FIPS provider with it"); you MUST NOT build/use your own FIPS provider.
- `mcr.microsoft.com/dotnet/{sdk,aspnet,runtime-deps}:10.0-resolute` = Ubuntu 26.04 with OpenSSL 3.5.5
  (no `fips.so` shipped). Default `10.0` (Ubuntu 24.04) has OpenSSL 3.0.13 — too old; not used.
- **Spike results (scratch, Ubuntu 26.04):** 3.1.2 `enable-fips` builds unmodified with the distro gcc;
  the provider loads and is `active` under OpenSSL 3.5.5; RSA-1024 keygen is refused; a TLS 1.3 client
  offering `ChaCha20, AES-256-GCM` negotiates `TLS_AES_256_GCM_SHA384` in FIPS mode and
  `TLS_CHACHA20_POLY1305_SHA256` without the FIPS config.
- Operating environment: cert #4985's tested OEs do not include Ubuntu 26.04; running there relies on
  OpenSSL's vendor affirmation (the documented "other OpenSSL releases MAY use" clause). Recorded as a
  compliance note for the requirement owner, not a code issue.
- .NET on Linux performs all crypto (X509, RSA, SHA-256, RNG) through the system libcrypto, so with the
  FIPS config active .NET's own crypto is also FIPS-provider backed.
- .NET `SslStream` has no TLS 1.3 KeyUpdate API and no supported way to reach the `SSL*`.
- **ChaCha20-Poly1305 is not FIPS-approved.** In FIPS mode only `TLS_AES_256_GCM_SHA384` is offered.
  This deviates from ICD §5.3.2's two-suite ClientHello and is inherent to FIPS — documented for the
  requirement owner. The configured list stays in ICD order, so a non-FIPS run still offers ChaCha20
  first. Likewise X25519/X448/ML-KEM hybrids are not approved; groups are pinned to NIST curves (below).

## Approaches considered

1. **C shim over OpenSSL + C# P/Invoke, memory-BIO engine (chosen).** A small C library
   (`libmsmttls.so`) owns `SSL_CTX`/`SSL` with two memory BIOs, exposing a flat byte-in/byte-out API.
   It mirrors how the library drives BouncyCastle today (offer input / drain output / drain application
   data), so only the TLS layer changes. ICD TLS settings, peer verification, CRLs and `SSL_key_update`
   live in C where OpenSSL's macros and callbacks are natural.
2. `SslStream` for TLS + a C helper only for KeyUpdate — needs the internal `SSL*` via reflection on .NET
   private fields; breaks silently on runtime updates. Rejected.
3. Pure P/Invoke to libssl, no C — several required calls are macros over `SSL_ctrl`/`SSL_CTX_ctrl`,
   and the client-hello/verify callbacks would be managed callbacks invoked from native code mid-handshake.
   More fragile than a small C file. Rejected.

User decisions: containers only (BouncyCastle removed); FIPS provider **3.1.2 (#4985)** loaded into
Ubuntu 26.04's OpenSSL 3.5.5, version as a Docker build argument; **CRL files now** (no OCSP).

## Design

### Native shim `native/msmttls/` (`msmttls.c`, `msmttls.h`, `Makefile`)

Built against the image's `libssl-dev` (OpenSSL 3.5.x headers), linked to `libssl.so.3`/`libcrypto.so.3`.

**Context** — `msmt_ctx_new(is_server, cert_pem, key_pem, ca_pem, crl_pem /*nullable*/, require_fqdn)`;
one per (credentials, role, requireFqdn), cached by C#:
- `TLS_method()`, min = max = `TLS1_3_VERSION` (supported_versions = {0x0304} only).
- `SSL_CTX_set_ciphersuites("TLS_CHACHA20_POLY1305_SHA256:TLS_AES_256_GCM_SHA384")` (ICD order; the
  FIPS provider removes ChaCha20 — proven by the spike).
- `SSL_CTX_set1_groups_list("secp256r1:secp384r1:secp521r1")` so the first ClientHello carries an
  approved key share in both modes (OpenSSL 3.5's default list starts with X25519MLKEM768/X25519).
- `SSL_CTX_set1_sigalgs_list` and `SSL_CTX_set1_client_sigalgs_list` =
  `rsa_pss_rsae_sha256:rsa_pss_rsae_sha384:rsa_pss_rsae_sha512` (today's RSA-PSS-only profile).
- `SSL_CTX_set_security_level(2)` — RSA ≥ 2048 for every certificate in the chain (stricter than today,
  which checked only the leaf) and no SHA-1 signatures.
- Own identity: leaf certificate + RSA private key from PEM; `SSL_CTX_check_private_key`. Only the leaf
  is sent (as today). Non-RSA identities are rejected on the C# side before calling native
  (`NotSupportedException`, as today).
- Trust: a fresh `X509_STORE` with only the configured CA certificates (no system roots — as today's
  `CustomRootTrust`). Intermediate CAs may be included there for chain building; the chain must end at a
  self-signed root in the store (no `PARTIAL_CHAIN`). `SSL_VERIFY_PEER | SSL_VERIFY_FAIL_IF_NO_PEER_CERT`
  on both roles (mutual TLS).
- Revocation: when CRLs are supplied, add them to the store and set
  `X509_V_FLAG_CRL_CHECK | X509_V_FLAG_CRL_CHECK_ALL` — every certificate in the peer chain must be
  covered by a current CRL from its issuer, else the handshake fails ("unable to get certificate CRL",
  "certificate revoked", "CRL has expired"). No CRLs configured → no revocation check (logged once as a
  warning by the gateway).
- Verify callback additionally rejects a peer leaf whose key is not RSA.
- `SSL_OP_NO_TICKET`, session cache off, no early data (a fresh full handshake every connection).
- Server: `SSL_CTX_set_client_hello_cb` parses the raw `server_name` extension via
  `SSL_client_hello_get0_ext(TLSEXT_TYPE_server_name)`; absent, malformed, or invalid →
  `*al = SSL_AD_UNRECOGNIZED_NAME; return SSL_CLIENT_HELLO_ERROR`. Valid = RFC 1123 DNS name (labels
  1–63 of `[A-Za-z0-9-]`, no leading/trailing hyphen, total ≤ 253) or, when `require_fqdn` is false, also
  an IPv4/IPv6 literal (today's `Uri.CheckHostName` rule; single labels like `localhost` count as DNS).
- `SSL_CTX_set_msg_callback` counts received TLS 1.3 KeyUpdate handshake messages (tests/diagnostics).

**Connection** — `msmt_conn_new(ctx, server_name /*client only*/)`: `SSL_new`, **two `BIO_s_mem`**
(unbounded, like BouncyCastle's buffers today; the C# credit system bounds memory), connect/accept
state. Client: `SSL_set_tlsext_host_name(server_name)` + `SSL_set1_host(server_name)` (OpenSSL 3 detects
IP literals itself) with `X509_CHECK_FLAG_NO_PARTIAL_WILDCARDS`.

Hostname-matching differences from today's hand-written matcher (documented, tests expect OpenSSL):
CN is consulted whenever the certificate has no DNS SAN (today: only when there is no SAN extension at
all); wildcards on public-suffix-like patterns (`*.com`) are rejected.

**Calls** (status: `OK=0, WANT_READ=1, CLOSED=2, ERROR=-1`; error text via `msmt_conn_error`):
- `msmt_conn_feed(in, len)` — write received bytes into the read BIO.
- `msmt_conn_handshake()` — `SSL_do_handshake`; OK when finished, WANT_READ while in progress.
- `msmt_conn_output_pending()` / `msmt_conn_take_output(buf, len)` — drain the write BIO. Called after
  **every** feed/handshake/read/write/key_update/shutdown: `SSL_read` may write a KeyUpdate reply or
  alert.
- `msmt_conn_write(data, len)` — `SSL_write_ex` (always completes into the unbounded BIO).
- `msmt_conn_read(buf, len, &n)` — `SSL_read_ex`; OK with n>0, WANT_READ, or CLOSED on close_notify.
- `msmt_conn_key_update()` — `SSL_key_update(SSL_KEY_UPDATE_REQUESTED)` then `SSL_do_handshake()` so the
  KeyUpdate is written immediately (it is otherwise deferred to the next write). Client side only, as
  today; the server answers each one automatically.
- `msmt_conn_shutdown()` — `SSL_shutdown` (close_notify into the write BIO).
- `msmt_conn_peer_cert_der(buf, len)` — `SSL_get1_peer_certificate` → DER.
- `msmt_conn_cipher_name()`, `msmt_conn_key_updates_received()`, `msmt_conn_error(buf, len)` (OpenSSL
  error queue + `X509_verify_cert_error_string`), `msmt_conn_free`, `msmt_ctx_free`.
- Global: `msmt_fips_status()` → 1 iff `OSSL_PROVIDER_available(NULL, "fips")` **and**
  `EVP_default_properties_is_fips_enabled(NULL)`; `msmt_openssl_version()`.

Thread safety: one connection is only touched under the C# channel's existing `protocolLock`.

### C# changes in `Msmt.Core`

- Delete `MsmtBcCryptography`, `RekeyableTlsClientProtocol`, BouncyCastle `global using`s and the
  `BouncyCastle.Cryptography` package reference.
- `Internal/Native/MsmtTlsNative.cs`: `[LibraryImport("msmttls")]` declarations + `SafeHandle` types.
  A missing native library surfaces as a clear `PlatformNotSupportedException` ("MSMT TLS requires
  libmsmttls and OpenSSL 3; run in the Linux container").
- `MsmtTlsClient(credentials, target)` / `MsmtTlsServer(credentials, requireFqdn)` become plain
  configuration holders (no base class) keeping `ServerIdentity` / `ClientIdentity`.
- `MsmtTlsContextCache`: builds/caches native contexts per (credentials, role, requireFqdn) via a
  `ConditionalWeakTable` keyed by `MsmtCredentials`; PEM exported from `MsmtCredentials` (`Identity`
  leaf + RSA PKCS#8 key; `TrustedAuthorities` bundle; CRLs).
- `MsmtCredentials`: new optional `IReadOnlyList<byte[]> CertificateRevocationLists` (DER or PEM bytes;
  default empty) and `WithCrlFiles(params string[] paths)` helper. Additive only.
- `MsmtTlsChannel`: same loops, locking, credits, stall timeout and `IMsmtTlsChannel` contract; the
  BouncyCastle calls map 1:1 to the native calls. Peer identity comes from `peer_cert_der` →
  `X509Certificate2` → `MsmtIdentity`. Handshake failures surface as `IOException` carrying OpenSSL's
  reason. Internal `NegotiatedCipherSuite` and `KeyUpdatesReceived` for tests.
- Public `MsmtFips` static: `bool IsEnabled`, `string OpenSslVersion`.
- Known limitation (documented): `MsmtCredentials.FromStore` relies on .NET's Linux X509Store (PKCS#12
  files), which may use algorithms unavailable under `fips=yes`; PEM files are the supported path.

### Gateway

- `Gateway:RequireFips` (default **true** in the container config; tests set it per run). Startup fails
  with a clear message if required and `MsmtFips.IsEnabled` is false. `/health` and `/node` report
  `fips` and the OpenSSL version; the console header shows it.
- `Gateway:Certificate:CrlPem` (optional, one or more files). If unset, startup logs a warning that
  revocation is not checked.
- `DevCertificateGenerator`: adds the node name as a SAN DNS entry (container peers address each other
  as `node-a` / `node-b`) and writes a CA-signed CRL `ca.crl.pem` (empty, 30-day validity; `--revoke
  <node>` regenerates it with that node revoked, for demos and tests).

### Container (`Dockerfile`, `docker/openssl-fips.cnf`, `docker-compose.yml`)

Multi-stage, x86_64, on `ubuntu:26.04` / `10.0-resolute`:
1. **fips** — download `openssl-${FIPS_VERSION:-3.1.2}.tar.gz`, verify the pinned SHA-256,
   `./Configure enable-fips && make && make install_fips`, then generate the module config **with the
   3.1.2 build's own `openssl fipsinstall -self_test_onload`** (no `install-status`, so the config is
   valid on any host the image runs on; self-tests run at every load). Output: `fips.so` +
   `fipsmodule.cnf`.
2. **native** — `gcc` + `libssl-dev`, build `libmsmttls.so`.
3. **build** — SDK: restore, build, publish `Msmt.Gateway`; native lib copied next to the app.
4. **test** — build output + native lib + FIPS files; runs the whole test suite **twice**: with
   `OPENSSL_CONF=/etc/ssl/openssl-fips.cnf` (FIPS) and with the distro default config (non-FIPS).
5. **runtime** — `aspnet:10.0-resolute`, `fips.so` in the OpenSSL modules dir, the copied
   `fipsmodule.cnf`, `openssl-fips.cnf` (activates `fips` + `base` only,
   `default_properties = fips=yes`), `ENV OPENSSL_CONF`, non-root user.

`docker-compose.yml`: one-shot `certs` service (gateway `generate-certs` into a volume, incl. CRL),
`node-a` and `node-b` (HTTP 6001/6002 on the host; MSMT on the compose network as `node-a:5001` /
`node-b:5002`, `ServerName` = node name), SQLite on volumes.

### Tests

- All `Msmt.Core.Tests` and `Msmt.Gateway.Tests` run in the `test` stage, twice (FIPS, non-FIPS).
  Tests needing something FIPS forbids (RSA-1024 fixtures) run only in the non-FIPS pass and are
  reported as skipped in the FIPS pass; FIPS-specific assertions run only in the FIPS pass.
- `MsmtBcCryptographyTests` are replaced by handshake-level tests against the OpenSSL engine: untrusted
  CA; expired cert; wrong server name; IP SAN; wildcard and CN rules (OpenSSL semantics); intermediate CA
  supplied in `TrustedAuthorities`; ECDSA leaf rejected; RSA < 2048 rejected (OpenSSL's reason);
  missing SNI rejected; `require_fqdn` rejects IP SNI; RSA-PSS only; TLS 1.2-only client refused.
- CRL: valid CRL → accepted; peer revoked → handshake fails "certificate revoked"; CRLs configured but
  none for the issuer → fails; expired CRL → fails; no CRLs configured → accepted.
- FIPS pass: negotiated suite `TLS_AES_256_GCM_SHA384`, `MsmtFips.IsEnabled`. Non-FIPS pass:
  `TLS_CHACHA20_POLY1305_SHA256` (ICD order honoured).
- Rekey: with `RekeyLimit = n` the **server's** `KeyUpdatesReceived == n − 1` after n messages.
- Gateway: `RequireFips=true` without FIPS fails startup with the documented message.

### Documentation

README (container workflow, FIPS and compliance notes: ChaCha20 deviation, OE affirmation, CRLs),
`src/Msmt.Core/Docs/Components/TlsLayer.md` and `Architecture.md` (engine change),
`LICENSE-THIRD-PARTY.md` (OpenSSL, Apache-2.0; BouncyCastle entry removed from dependencies).

## Left to the builder

Exact C function bodies and error-text formatting, SafeHandle shapes, test fixture helpers, compose
volume names.

## Builder's calls (open to change)

- `require_fqdn` keeps today's semantics (single-label names count as DNS names).
- Groups pinned to secp256r1/384r1/521r1 in both modes.
- KeyUpdate counter exposed internally for tests.
- Leaf-only certificate presentation; intermediates go in `TrustedAuthorities`.
- Tests run twice (FIPS and non-FIPS) in the test stage.
- x86_64 only for now.
