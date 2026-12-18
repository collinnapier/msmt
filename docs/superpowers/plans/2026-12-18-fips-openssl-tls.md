# FIPS OpenSSL TLS Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Replace BouncyCastle with a small C library over OpenSSL so MSMT TLS (incl. KeyUpdate rekeying and CRL checks) runs under the validated OpenSSL 3.1.2 FIPS provider in a Linux container.

**Architecture:** `native/msmttls` (C) owns `SSL_CTX`/`SSL` over two memory BIOs and exposes a flat byte-in/byte-out API; `Msmt.Core`'s `MsmtTlsChannel` keeps its loops and `IMsmtTlsChannel` contract and calls the native API through `LibraryImport`. The gateway gains a FIPS startup check and CRL config; the Dockerfile (done) builds, tests (FIPS + non-FIPS) and ships it.

**Tech Stack:** C (OpenSSL 3.5 headers, gcc), .NET 10 `LibraryImport`/`SafeHandle`, xUnit, Docker (Ubuntu 26.04 / `10.0-resolute`), OpenSSL FIPS provider 3.1.2.

**Spec:** `docs/superpowers/specs/2026-12-17-fips-openssl-tls-design.md`

## Global Constraints

- TLS 1.3 only; ciphersuites string exactly `TLS_CHACHA20_POLY1305_SHA256:TLS_AES_256_GCM_SHA384`.
- Groups exactly `secp256r1:secp384r1:secp521r1`; sigalgs (server and client) exactly `rsa_pss_rsae_sha256:rsa_pss_rsae_sha384:rsa_pss_rsae_sha512`; security level 2.
- Mutual TLS always; trust only the configured CA certificates; leaf-only presentation; no tickets/resumption/early data.
- Server aborts with `unrecognized_name` when SNI is absent/invalid; IP literal SNI allowed only when `requireFullyQualifiedHostname` is false.
- CRLs optional; when present: `X509_V_FLAG_CRL_CHECK | X509_V_FLAG_CRL_CHECK_ALL`.
- Only the client calls key update (`SSL_KEY_UPDATE_REQUESTED`), flushed immediately.
- Public API of `Msmt.Core` unchanged except additive `MsmtCredentials.CertificateRevocationLists` and `MsmtFips`.
- No BouncyCastle anywhere (package, usings, docs as a dependency).
- Native library file name `libmsmttls.so`, import name `msmttls`; installed to `/usr/local/lib` in images.
- All tests run in `docker build --target test .` (FIPS pass then non-FIPS pass); `MSMT_TEST_EXPECT_FIPS=1|0` tells tests which pass they are in.

## Review Focus

1. Peer sends `KeyUpdate(update_requested)` while this side only reads → the reply KeyUpdate must still be flushed (output drained after every read). Test: Task 2 `Rekey_ServerCountsKeyUpdates` exercises a client rekey with the server only reading.
2. Large writes (3 MB) and concurrent bidirectional traffic must not deadlock with memory BIOs. Covered by existing `Write_LargePayload_ArrivesIntact` / `ConcurrentTraffic_*`, which must pass unchanged.
3. Handshake failure must surface OpenSSL's reason, not a bare error code. Test: Task 2 `Handshake_ExpiredPeer_ReportsReason` asserts message contains `certificate has expired`.
4. Native library missing (e.g. Windows) → clear `PlatformNotSupportedException`, not `DllNotFoundException`. Covered by `MsmtTlsNative` wrapping; asserted in Task 2 `MsmtFips_ReportsStatus` (smoke) and by message text in code review.
5. `RequireFips=true` on a non-FIPS process must stop startup with an actionable message. Test: Task 3 `Startup_RequireFipsWithoutFips_Fails` (non-FIPS pass only).

---

### Task 1: Native library `libmsmttls`

**Files:**
- Create: `native/msmttls/msmttls.h`, `native/msmttls/msmttls.c`, `native/msmttls/Makefile`, `native/msmttls/test_msmttls.c`
- Modify: `Dockerfile` (native stage runs `make test` under the FIPS config and the default config)

**Interfaces — Produces (C ABI, all `int` status `MSMT_OK=0, MSMT_WANT_READ=1, MSMT_CLOSED=2, MSMT_ERROR=-1`):**
```c
typedef struct msmt_ctx msmt_ctx; typedef struct msmt_conn msmt_conn;
int  msmt_fips_status(void);                       /* 1 iff fips provider available && default props fips=yes */
const char *msmt_openssl_version(void);
msmt_ctx *msmt_ctx_new(int is_server, const char *cert_pem, const char *key_pem, const char *ca_pem,
                       const char *crl_pem /* NULL = none */, int require_fqdn, char *err, size_t err_len);
void msmt_ctx_free(msmt_ctx *);
msmt_conn *msmt_conn_new(msmt_ctx *, const char *server_name /* client only, else NULL */);
void msmt_conn_free(msmt_conn *);
int  msmt_conn_feed(msmt_conn *, const uint8_t *in, size_t len);
int  msmt_conn_handshake(msmt_conn *);              /* OK when done, WANT_READ in progress */
size_t msmt_conn_output_pending(msmt_conn *);
size_t msmt_conn_take_output(msmt_conn *, uint8_t *out, size_t len);
int  msmt_conn_write(msmt_conn *, const uint8_t *data, size_t len);
int  msmt_conn_read(msmt_conn *, uint8_t *buf, size_t len, size_t *read);
int  msmt_conn_key_update(msmt_conn *);
int  msmt_conn_shutdown(msmt_conn *);
int  msmt_conn_peer_cert_der(msmt_conn *, uint8_t *buf, size_t len); /* returns DER length, -1 none */
const char *msmt_conn_cipher_name(msmt_conn *);
int  msmt_conn_key_updates_received(msmt_conn *);
size_t msmt_conn_error(msmt_conn *, char *buf, size_t len);         /* last error text */
```

- [ ] **Step 1: Write `test_msmttls.c`** — generates a CA + two RSA-3072 leaves (SAN `DNS:localhost`) in memory with EVP/X509 APIs, pumps two `msmt_conn`s against each other in a loop (take_output → feed), and asserts: handshake completes; `write`/`read` round-trips 3 MB; after client `key_update` + one write, server `key_updates_received == 1`; cipher is `TLS_AES_256_GCM_SHA384` when `msmt_fips_status()==1` else `TLS_CHACHA20_POLY1305_SHA256`; client with `server_name="wrong.example"` fails with error text containing `hostname mismatch` or `certificate verify failed`; a server ctx and client conn with `server_name=NULL` (no SNI) fails on the server. Prints `PASS`/`FAIL lines`, exits non-zero on any failure.
- [ ] **Step 2: `make test` in the native stage → FAIL** (library missing symbols).
- [ ] **Step 3: Implement `msmttls.c`** per spec "Native shim"; `Makefile` targets `libmsmttls.so` (`-shared -fPIC -O2 -Wall -Wextra -Werror`, `-lssl -lcrypto`) and `test`.
- [ ] **Step 4: Native stage `make test` under `OPENSSL_CONF=/etc/ssl/openssl-fips.cnf` (needs fips files copied in) and default → both PASS.** Run: `docker build --target native .`
- [ ] **Step 5: Commit** `feat(native): libmsmttls OpenSSL TLS 1.3 engine for MSMT`.

### Task 2: `Msmt.Core` on libmsmttls; BouncyCastle removed; CRLs; `MsmtFips`

**Files:**
- Create: `src/Msmt.Core/src/Internal/Native/MsmtTlsNative.cs` (imports + `SafeHandle`s `MsmtTlsContextHandle`, `MsmtTlsConnectionHandle`), `src/Msmt.Core/src/Internal/MsmtTlsContextCache.cs`, `src/Msmt.Core/src/Public/MsmtFips.cs`
- Modify: `MsmtTlsChannel.cs`, `MsmtTlsClient.cs`, `MsmtTlsServer.cs`, `MsmtCredentials.cs`, `Using.cs`, `Msmt.Core.csproj` (remove BouncyCastle; `AllowUnsafeBlocks`), `Msmt.Core.Tests` `Using.cs`, `TestMsmtCertificates.cs` (CRL builder)
- Delete: `MsmtBcCryptography.cs`, `RekeyableTlsClientProtocol.cs`, `tests/.../MsmtBcCryptographyTests.cs`
- Test: `tests/Msmt.Core.Tests/src/Integration/MsmtTlsHandshakeTests.cs`, existing `MsmtTlsChannelTests.cs`, `tests/Msmt.Core.Tests/src/TestFips.cs`

**Interfaces — Produces:**
- `public static class MsmtFips { public static bool IsEnabled { get; } public static string OpenSslVersion { get; } }`
- `MsmtCredentials.CertificateRevocationLists : IReadOnlyList<X509Crl-as-byte[]>` — `public IReadOnlyList<byte[]> CertificateRevocationLists { get; init; } = [];` (each DER or PEM); `public MsmtCredentials WithCrlFiles(params string[] paths)`.
- `internal sealed class MsmtTlsClient(MsmtCredentials credentials, MsmtNameTarget target)` with `Credentials`, `Target`, `MsmtIdentity? ServerIdentity { get; internal set; }`; `internal sealed class MsmtTlsServer(MsmtCredentials credentials, bool requireFullyQualifiedHostname)` with `ClientIdentity`.
- `MsmtTlsChannel` internal additions: `string? NegotiatedCipherSuite`, `int KeyUpdatesReceived`.
- `TestFips.ExpectFips : bool?` (from `MSMT_TEST_EXPECT_FIPS`), `[FipsOnlyFact]`, `[NonFipsOnlyFact]` (xUnit `FactAttribute` subclasses setting `Skip` with a reason).

- [ ] **Step 1: Tests.** Keep `MsmtTlsChannelTests` (they must pass unchanged). New `MsmtTlsHandshakeTests` (each builds a server/client pair via a shared helper with chosen credentials/server name/SNI):
  - `Handshake_TrustedPeers_ExposeIdentities` → `ServerIdentity.Subject == "CN=msmt-server"`, `ClientIdentity.Subject == "CN=msmt-client"`.
  - `Handshake_UntrustedCa_Fails`; `Handshake_ExpiredPeer_ReportsReason` (message contains `certificate has expired`); `Handshake_WrongServerName_Fails`; `Handshake_IntermediateInTrustedAuthorities_Succeeds`; `Handshake_EcdsaPeer_Fails`; `[NonFipsOnlyFact] Handshake_Rsa1024Peer_Fails`.
  - `Handshake_IpSniWithRequireFqdn_Fails` (client `ServerName="127.0.0.1"`, server `requireFqdn: true`); `Handshake_NoSni_FailsOnServer` (target `ServerName=""` → no SNI).
  - CRL: `Crl_NotRevoked_Succeeds`; `Crl_PeerRevoked_FailsWithReason` (`certificate revoked`); `Crl_ConfiguredButMissingForIssuer_Fails`; `Crl_Expired_Fails`.
  - `[FipsOnlyFact] Cipher_InFips_IsAes256Gcm` (`TLS_AES_256_GCM_SHA384`, `MsmtFips.IsEnabled`); `[NonFipsOnlyFact] Cipher_WithoutFips_IsChaCha20First` (`TLS_CHACHA20_POLY1305_SHA256`, `!MsmtFips.IsEnabled`).
  - `Rekey_ServerCountsKeyUpdates`: client writes 5 messages calling `Rekey()` between them while server only reads → server `KeyUpdatesReceived == 4`; then server→client data still flows.
  - `Credentials_EcdsaIdentity_Throws NotSupportedException` when building a channel.
- [ ] **Step 2: Run** `docker build --target test .` → FAIL (compile: types missing).
- [ ] **Step 3: Implement.** Native interop with `LibraryImport("msmttls")`; `DllNotFoundException` rethrown as `PlatformNotSupportedException("MSMT TLS requires libmsmttls and OpenSSL 3 (run in the Linux container): ...")`. Context cache keyed by `MsmtCredentials` via `ConditionalWeakTable<MsmtCredentials, ConcurrentDictionary<(bool server, bool fqdn), MsmtTlsContextHandle>>`. PEM export: `Identity.ExportCertificatePem()`, RSA key `ExportPkcs8PrivateKeyPem()` (non-RSA → `NotSupportedException("Only RSA MSMT identity certificates are supported.")`), CAs concatenated, CRLs normalised to PEM. Channel: replace BouncyCastle calls 1:1; drain output after every native call; map `MSMT_ERROR` to `IOException(error text)`; `CLOSED` from read completes inbound.
- [ ] **Step 4: Run** `docker build --target test .` → both passes green (Msmt.Core + Gateway).
- [ ] **Step 5: Commit** `feat(core): run MSMT TLS on OpenSSL via libmsmttls; remove BouncyCastle; CRL support`.

### Task 3: Gateway FIPS check, CRL config, container-friendly certs

**Files:**
- Modify: `Configuration/GatewayOptions.cs` (`bool RequireFips` default false; `CertificateOptions.CrlPem : string[]`), `GatewayApp.cs` (FIPS check + CRL loading + warning), `Transport/MsmtTransportFactory.cs` (`LoadCredentials` adds CRLs), `Api/HealthEndpoints.cs` (`fips`, `openSsl`), `Api/Console/index.html` (header shows FIPS state), `Certificates/DevCertificateGenerator.cs` (node-name SAN; `ca.crl.pem`; `revoke` list), `Program.cs` (`generate-certs [dir] [--force] [--revoke node]`)
- Test: `tests/Msmt.Gateway.Tests/` — `GatewayFipsTests.cs`, `DevCertificateGeneratorTests.cs`, `ApiTests.cs`, `TestNode.cs` (CRL path)

**Interfaces — Produces:** `DevCertificateGenerator.Generate(string directory, IEnumerable<string> nodeNames, bool force, IEnumerable<string>? revoke = null)` writing `ca.crl.pem`.

- [ ] **Step 1: Tests.** `[NonFipsOnlyFact] Startup_RequireFipsWithoutFips_Fails` (exception message contains `RequireFips` and `OPENSSL_CONF`); `[FipsOnlyFact] Startup_RequireFipsWithFips_Starts`; `Node_ReportsFipsState` (`fips` equals `MsmtFips.IsEnabled`); `Generate_WritesCrlAndNodeSan` (SAN contains `node-a`; `ca.crl.pem` parses, signed by CA, 0 entries); `Generate_Revoke_ListsNodeSerial`; e2e `RevokedPeer_IsRejected` (B configured with CRL revoking node-a → A's row `Failed` or still `Pending` with `lastError` containing `revoked`).
- [ ] **Step 2: Run test stage → FAIL.**
- [ ] **Step 3: Implement.** CRL via `CertificateRevocationListBuilder` signed by the CA key (30-day `nextUpdate`).
- [ ] **Step 4: Run test stage → green.**
- [ ] **Step 5: Commit** `feat(gateway): FIPS startup check, CRL configuration, container-ready demo certificates`.

### Task 4: Compose, container config, docs

**Files:**
- Create: `docker-compose.yml`, `src/Msmt.Gateway/appsettings.Container.json` (AllowedHosts `*` inside container is not used — keep `localhost;127.0.0.1`; ListenPort from env)
- Modify: `README.md`, `src/Msmt.Core/Docs/Components/TlsLayer.md`, `src/Msmt.Core/Docs/Architecture.md`, `LICENSE-THIRD-PARTY.md`, `.gitignore`

- [ ] **Step 1:** Compose: `certs` (one-shot `generate-certs /certs`), `node-a`, `node-b` from the `runtime` target; env-configured peers (`node-b:5002`, `ServerName=node-b`, `ExpectedSubject=CN=node-b`, CRL `/certs/ca.crl.pem`), `Gateway__RequireFips=true`, volumes for certs/DBs, host ports 6001/6002 → 8080.
- [ ] **Step 2: Verify:** `docker compose up -d --build`; POST A→B and B→A via `localhost:6001/6002`; both `Sent`; `/node` reports `fips: true`; `docker compose down -v`.
- [ ] **Step 3:** Docs: README container workflow + compliance notes (ChaCha20 deviation, OE affirmation, CRLs, FromStore limitation, hostname-matching differences); TlsLayer/Architecture rewritten for OpenSSL; third-party notices (OpenSSL Apache-2.0; BouncyCastle removed).
- [ ] **Step 4: Commit** `feat: docker compose two-node FIPS demo; docs for the OpenSSL engine`.

### Task 5: Final review and AI-slop pass

- [ ] Whole-branch review by a fresh reviewer (per executing-plans).
- [ ] Slop review of everything changed on `feat/fips-openssl` (and the gateway it builds on): run the `simplify` skill; remove verbose/obvious comments, dead code, needless abstractions, defensive noise, inconsistent naming. Test stage green after.
