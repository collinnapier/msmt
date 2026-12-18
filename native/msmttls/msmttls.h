/*
 * libmsmttls - MSMT's TLS 1.3 engine over OpenSSL.
 *
 * A connection never touches a socket: received bytes are fed in with msmt_conn_feed and bytes to send
 * are drained with msmt_conn_take_output, after every call. The caller serialises all calls on one
 * connection; different connections and the shared context may be used from different threads.
 */
#ifndef MSMTTLS_H
#define MSMTTLS_H

#include <stddef.h>
#include <stdint.h>

#define MSMT_OK 0
#define MSMT_WANT_READ 1
#define MSMT_CLOSED 2
#define MSMT_ERROR (-1)

typedef struct msmt_ctx msmt_ctx;
typedef struct msmt_conn msmt_conn;

/* 1 if the FIPS provider is loaded and algorithm fetches default to fips=yes, else 0. */
int msmt_fips_status(void);
const char *msmt_openssl_version(void);

/*
 * Creates the shared configuration for one role. PEM inputs: this node's leaf certificate, its RSA
 * private key, the trusted CA certificates, and optionally CRLs (NULL or "" = no revocation checking).
 * On failure returns NULL and writes the reason to err.
 */
msmt_ctx *msmt_ctx_new(int is_server, const char *cert_pem, const char *key_pem, const char *ca_pem,
                       const char *crl_pem, int require_fqdn, char *err, size_t err_len);
void msmt_ctx_free(msmt_ctx *ctx);

/* server_name: the client's SNI and expected certificate name. MSMT always passes one; NULL (used by the
 * native tests to check the server side) sends no SNI and skips host-name verification. Ignored for servers. */
msmt_conn *msmt_conn_new(msmt_ctx *ctx, const char *server_name);
void msmt_conn_free(msmt_conn *conn);

int msmt_conn_feed(msmt_conn *conn, const uint8_t *in, size_t len);
int msmt_conn_handshake(msmt_conn *conn);
size_t msmt_conn_output_pending(msmt_conn *conn);
size_t msmt_conn_take_output(msmt_conn *conn, uint8_t *out, size_t len);
int msmt_conn_write(msmt_conn *conn, const uint8_t *data, size_t len);
int msmt_conn_read(msmt_conn *conn, uint8_t *buf, size_t len, size_t *read);
/* Sends a TLS 1.3 KeyUpdate requesting the peer update too. */
int msmt_conn_key_update(msmt_conn *conn);
int msmt_conn_shutdown(msmt_conn *conn);

/* Copies the peer's DER certificate into buf and returns its length (with buf NULL: just the length);
 * -1 if there is none or buf is too small. */
int msmt_conn_peer_cert_der(msmt_conn *conn, uint8_t *buf, size_t len);
const char *msmt_conn_cipher_name(msmt_conn *conn);
int msmt_conn_key_updates_received(msmt_conn *conn);
/* Copies the reason for the last MSMT_ERROR; returns its length. */
size_t msmt_conn_error(msmt_conn *conn, char *buf, size_t len);

#endif
