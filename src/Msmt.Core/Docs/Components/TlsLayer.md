# TLS layer

`native/msmttls` (C, OpenSSL 3) → `MsmtTlsNative` (P/Invoke) → `MsmtTlsContext` / `MsmtTlsConnection` →
`MsmtTlsChannel`. `MsmtTlsClient` / `MsmtTlsServer` carry one connection's settings in and the verified peer
identity out.

## libmsmttls

A context (`msmt_ctx_new`) holds everything that is the same for every connection made with one set of
credentials in one role:

| ICD / MSMT rule | OpenSSL setting |
|-----------------|-----------------|
| TLS 1.3 only (§5.3.3) | min = max = `TLS1_3_VERSION` |
| Cipher suites in order (§5.3.2) | `TLS_CHACHA20_POLY1305_SHA256:TLS_AES_256_GCM_SHA384`; the FIPS provider removes ChaCha20 |
| Approved key exchange | groups `secp256r1:secp384r1:secp521r1` |
| RSA identities, RSA-PSS signatures | sigalgs (both directions) `rsa_pss_rsae_sha256/384/512`; a non-RSA peer leaf is rejected in the verify callback |
| Key sizes (NIST SP 800-131A) | security level 2: RSA ≥ 2048 bits everywhere in the chain, no SHA-1 |
| Mutual authentication | `SSL_VERIFY_PEER \| SSL_VERIFY_FAIL_IF_NO_PEER_CERT` in both roles |
| Trust | an `X509_STORE` holding only `MsmtCredentials.TrustedAuthorities`; the chain must end at a root in it |
| Revocation (§5.3.1) | when CRLs are given: `X509_V_FLAG_CRL_CHECK \| X509_V_FLAG_CRL_CHECK_ALL` |
| SNI required (§5.3.4) | server `client_hello_cb`: no, malformed or invalid `server_name` → `unrecognized_name` alert |
| Fresh handshake per connection | no tickets, no session cache, no early data |

A connection (`msmt_conn_new`) runs over two growable memory BIOs. The client sends its target's server name
as SNI and checks it against the server certificate (`SSL_set1_host`, no partial wildcards). Every call can
produce bytes to send: a KeyUpdate reply from a read, or an alert from a failure. So the caller drains the
output (`msmt_conn_take_output`) after every call. `msmt_conn_key_update` schedules a KeyUpdate that also
asks the peer to update, then sends it immediately. Received KeyUpdates are counted, which the tests use.

`make test` runs native tests (two connections pumped against each other in memory). The Dockerfile runs
them under the FIPS configuration and the default one.

## .NET side

- **`MsmtTlsContext.For(credentials, isServer, requireFqdn)`** builds the native context once per credentials
  object and role, cached in a `ConditionalWeakTable`, from PEM exported out of `MsmtCredentials`: the identity
  certificate, its RSA key as PKCS#8, the trusted authorities, and the CRLs. A non-RSA identity throws
  `NotSupportedException`. If the native library is missing, for example on Windows, `PlatformNotSupportedException`
  is thrown.
- **`MsmtTlsConnection`** wraps one native connection. It handles status codes (`MSMT_ERROR` becomes an
  `IOException` carrying OpenSSL's reason, such as "certificate verify failed: certificate has expired"),
  draining output, reading all available application data, and the peer certificate.
- **`MsmtTlsChannel`** holds the socket loops. The handshake loop sends output (including a failure's alert)
  and feeds received bytes until the handshake completes. Then a read loop feeds the socket into the
  engine and moves decrypted data into a bounded channel, and a single write loop sends engine output in
  order, with send credits for backpressure and a stall timeout. All engine calls happen under one lock.
- **`MsmtFips.IsEnabled`** is true when the `fips` provider is loaded and fetches default to `fips=yes`.
