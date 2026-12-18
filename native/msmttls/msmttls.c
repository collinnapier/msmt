/* libmsmttls - see msmttls.h. TLS settings follow the MSMT ICD (section 5.3). */
#define _POSIX_C_SOURCE 200809L
#include "msmttls.h"

#include <arpa/inet.h>
#include <ctype.h>
#include <openssl/err.h>
#include <openssl/evp.h>
#include <openssl/pem.h>
#include <openssl/provider.h>
#include <openssl/ssl.h>
#include <openssl/x509v3.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

/* ICD order. Under the FIPS provider ChaCha20-Poly1305 is unavailable and OpenSSL drops it. */
static const char CIPHER_SUITES[] = "TLS_CHACHA20_POLY1305_SHA256:TLS_AES_256_GCM_SHA384";
/* NIST curves only, so the first ClientHello carries a FIPS-approved key share. */
static const char GROUPS[] = "secp256r1:secp384r1:secp521r1";
static const char SIGNATURE_ALGORITHMS[] = "rsa_pss_rsae_sha256:rsa_pss_rsae_sha384:rsa_pss_rsae_sha512";

struct msmt_ctx {
    SSL_CTX *ssl_ctx;
    int is_server;
    int require_fqdn;
};

struct msmt_conn {
    SSL *ssl;
    msmt_ctx *ctx;
    int key_updates_received;
    char error[1024];
};

static void append(char *buf, size_t len, const char *text)
{
    size_t used = strlen(buf);
    if (used + 1 >= len) return;
    snprintf(buf + used, len - used, "%s%s", used ? "; " : "", text);
}

static void append_openssl_errors(char *buf, size_t len)
{
    unsigned long code;
    char line[256];
    while ((code = ERR_get_error()) != 0) {
        ERR_error_string_n(code, line, sizeof line);
        append(buf, len, line);
    }
}

static int fail(msmt_conn *conn)
{
    long verify = SSL_get_verify_result(conn->ssl);
    if (verify != X509_V_OK) {
        char line[256];
        snprintf(line, sizeof line, "certificate verify failed: %s", X509_verify_cert_error_string(verify));
        append(conn->error, sizeof conn->error, line);
    }
    append_openssl_errors(conn->error, sizeof conn->error);
    if (!conn->error[0]) append(conn->error, sizeof conn->error, "TLS failure without an OpenSSL reason");
    return MSMT_ERROR;
}

static int status(msmt_conn *conn, int ret)
{
    switch (SSL_get_error(conn->ssl, ret)) {
    case SSL_ERROR_WANT_READ:
    case SSL_ERROR_WANT_WRITE:
        return MSMT_WANT_READ;
    case SSL_ERROR_ZERO_RETURN:
        return MSMT_CLOSED;
    default:
        return fail(conn);
    }
}

static void begin(msmt_conn *conn)
{
    ERR_clear_error();
    conn->error[0] = 0;
}

/* --- hostnames ------------------------------------------------------------------------------------ */

static int is_ip_literal(const char *name)
{
    unsigned char addr[16];
    return inet_pton(AF_INET, name, addr) == 1 || inet_pton(AF_INET6, name, addr) == 1;
}

/* RFC 1123 host name: labels of 1-63 letters, digits and hyphens, not starting or ending with a hyphen. */
static int is_dns_name(const char *name)
{
    size_t total = strlen(name);
    if (total == 0 || total > 253) return 0;
    size_t label = 0;
    for (const char *p = name;; p++) {
        if (*p == '.' || *p == 0) {
            if (label == 0 || label > 63 || p[-1] == '-' || p[-(long)label] == '-') return 0;
            if (*p == 0) return 1;
            label = 0;
        } else if (isalnum((unsigned char)*p) || *p == '-') {
            label++;
        } else {
            return 0;
        }
    }
}

/* Extracts the host_name entry of a raw server_name extension (RFC 6066) into out. */
static int sni_host_name(const unsigned char *ext, size_t len, char *out, size_t out_len)
{
    if (len < 2 || (size_t)((ext[0] << 8) | ext[1]) != len - 2) return 0;
    for (size_t i = 2; i + 3 <= len;) {
        unsigned type = ext[i];
        size_t name_len = (size_t)((ext[i + 1] << 8) | ext[i + 2]);
        i += 3;
        if (i + name_len > len) return 0;
        if (type == TLSEXT_NAMETYPE_host_name) {
            if (name_len == 0 || name_len >= out_len || memchr(ext + i, 0, name_len)) return 0;
            memcpy(out, ext + i, name_len);
            out[name_len] = 0;
            return 1;
        }
        i += name_len;
    }
    return 0;
}

/* ICD 5.3.4: servers abort connections without a valid server_name. */
static int on_client_hello(SSL *ssl, int *alert, void *arg)
{
    msmt_ctx *ctx = arg;
    msmt_conn *conn = SSL_get_app_data(ssl);
    const unsigned char *ext;
    size_t len;
    char name[256];

    if (!SSL_client_hello_get0_ext(ssl, TLSEXT_TYPE_server_name, &ext, &len)) {
        append(conn->error, sizeof conn->error, "client sent no server_name (SNI)");
    } else if (!sni_host_name(ext, len, name, sizeof name)) {
        append(conn->error, sizeof conn->error, "client sent a malformed server_name (SNI)");
    } else if (is_ip_literal(name) ? ctx->require_fqdn : !is_dns_name(name)) {
        /* The name is attacker-supplied: keep only host-name characters before it reaches any log. */
        for (char *p = name; *p; p++) {
            if (!isalnum((unsigned char)*p) && !strchr(".-:", *p)) *p = '?';
        }
        char line[320];
        snprintf(line, sizeof line, "client server_name '%s' is not an acceptable host name", name);
        append(conn->error, sizeof conn->error, line);
    } else {
        return SSL_CLIENT_HELLO_SUCCESS;
    }
    *alert = SSL_AD_UNRECOGNIZED_NAME;
    return SSL_CLIENT_HELLO_ERROR;
}

/* --- certificates --------------------------------------------------------------------------------- */

/* OpenSSL has verified the chain (and the security level the key sizes); MSMT also requires an RSA leaf. */
static int on_verify(int preverified, X509_STORE_CTX *store)
{
    if (!preverified || X509_STORE_CTX_get_error_depth(store) != 0) return preverified;
    if (EVP_PKEY_is_a(X509_get0_pubkey(X509_STORE_CTX_get_current_cert(store)), "RSA")) return 1;

    SSL *ssl = X509_STORE_CTX_get_ex_data(store, SSL_get_ex_data_X509_STORE_CTX_idx());
    msmt_conn *conn = SSL_get_app_data(ssl);
    append(conn->error, sizeof conn->error, "peer certificate key is not RSA");
    X509_STORE_CTX_set_error(store, X509_V_ERR_APPLICATION_VERIFICATION);
    return 0;
}

static void on_message(int write_p, int version, int content_type, const void *buf, size_t len, SSL *ssl, void *arg)
{
    (void)version;
    (void)arg;
    if (!write_p && content_type == SSL3_RT_HANDSHAKE && len > 0 && ((const unsigned char *)buf)[0] == SSL3_MT_KEY_UPDATE) {
        msmt_conn *conn = SSL_get_app_data(ssl);
        if (conn) conn->key_updates_received++;
    }
}

static BIO *pem_bio(const char *pem)
{
    return BIO_new_mem_buf(pem, -1);
}

/* Adds every certificate and CRL in pem to store; returns the number added, or -1 on a parse error. */
static int add_pem_objects(X509_STORE *store, const char *pem, int crls)
{
    BIO *bio = pem_bio(pem);
    int added = 0;
    for (;;) {
        int ok;
        if (crls) {
            X509_CRL *crl = PEM_read_bio_X509_CRL(bio, NULL, NULL, NULL);
            if (!crl) break;
            ok = X509_STORE_add_crl(store, crl);
            X509_CRL_free(crl);
        } else {
            X509 *cert = PEM_read_bio_X509(bio, NULL, NULL, NULL);
            if (!cert) break;
            ok = X509_STORE_add_cert(store, cert);
            X509_free(cert);
        }
        if (!ok) { added = -1; break; }
        added++;
    }
    BIO_free(bio);
    /* Running out of PEM blocks leaves a "no start line" error; anything else is a real parse error. */
    unsigned long last = ERR_peek_last_error();
    if (added >= 0 && last && ERR_GET_REASON(last) != PEM_R_NO_START_LINE) added = -1;
    else ERR_clear_error();
    return added;
}

static msmt_ctx *ctx_error(SSL_CTX *ssl_ctx, char *err, size_t err_len, const char *what)
{
    if (err && err_len) {
        err[0] = 0;
        append(err, err_len, what);
        append_openssl_errors(err, err_len);
    }
    SSL_CTX_free(ssl_ctx);
    return NULL;
}

msmt_ctx *msmt_ctx_new(int is_server, const char *cert_pem, const char *key_pem, const char *ca_pem,
                       const char *crl_pem, int require_fqdn, char *err, size_t err_len)
{
    ERR_clear_error();
    SSL_CTX *ssl_ctx = SSL_CTX_new(TLS_method());
    if (!ssl_ctx) return ctx_error(NULL, err, err_len, "cannot create TLS context");

    if (!SSL_CTX_set_min_proto_version(ssl_ctx, TLS1_3_VERSION) || !SSL_CTX_set_max_proto_version(ssl_ctx, TLS1_3_VERSION)
        || !SSL_CTX_set_ciphersuites(ssl_ctx, CIPHER_SUITES) || !SSL_CTX_set1_groups_list(ssl_ctx, GROUPS)
        || !SSL_CTX_set1_sigalgs_list(ssl_ctx, SIGNATURE_ALGORITHMS)
        || !SSL_CTX_set1_client_sigalgs_list(ssl_ctx, SIGNATURE_ALGORITHMS))
        return ctx_error(ssl_ctx, err, err_len, "cannot apply the MSMT TLS configuration");
    SSL_CTX_set_security_level(ssl_ctx, 2);
    SSL_CTX_set_options(ssl_ctx, SSL_OP_NO_TICKET);
    SSL_CTX_set_num_tickets(ssl_ctx, 0);
    SSL_CTX_set_session_cache_mode(ssl_ctx, SSL_SESS_CACHE_OFF);

    BIO *bio = pem_bio(cert_pem);
    X509 *cert = PEM_read_bio_X509(bio, NULL, NULL, NULL);
    BIO_free(bio);
    bio = pem_bio(key_pem);
    EVP_PKEY *key = PEM_read_bio_PrivateKey(bio, NULL, NULL, NULL);
    BIO_free(bio);
    int identity_ok = cert && key && EVP_PKEY_is_a(key, "RSA") && SSL_CTX_use_certificate(ssl_ctx, cert)
                      && SSL_CTX_use_PrivateKey(ssl_ctx, key) && SSL_CTX_check_private_key(ssl_ctx);
    X509_free(cert);
    EVP_PKEY_free(key);
    if (!identity_ok) return ctx_error(ssl_ctx, err, err_len, "cannot load this node's RSA certificate and private key");

    /* Trust only the configured authorities, never the system store. */
    X509_STORE *store = X509_STORE_new();
    SSL_CTX_set_cert_store(ssl_ctx, store);
    if (add_pem_objects(store, ca_pem, 0) <= 0) return ctx_error(ssl_ctx, err, err_len, "cannot load the trusted CA certificates");
    if (crl_pem && *crl_pem) {
        if (add_pem_objects(store, crl_pem, 1) <= 0) return ctx_error(ssl_ctx, err, err_len, "cannot load the CRLs");
        X509_STORE_set_flags(store, X509_V_FLAG_CRL_CHECK | X509_V_FLAG_CRL_CHECK_ALL);
    }

    SSL_CTX_set_verify(ssl_ctx, SSL_VERIFY_PEER | SSL_VERIFY_FAIL_IF_NO_PEER_CERT, on_verify);
    SSL_CTX_set_msg_callback(ssl_ctx, on_message);

    msmt_ctx *ctx = calloc(1, sizeof *ctx);
    if (!ctx) return ctx_error(ssl_ctx, err, err_len, "out of memory");
    ctx->ssl_ctx = ssl_ctx;
    ctx->is_server = is_server;
    ctx->require_fqdn = require_fqdn;
    if (is_server) SSL_CTX_set_client_hello_cb(ssl_ctx, on_client_hello, ctx);
    return ctx;
}

void msmt_ctx_free(msmt_ctx *ctx)
{
    if (!ctx) return;
    SSL_CTX_free(ctx->ssl_ctx);
    free(ctx);
}

/* --- connections ---------------------------------------------------------------------------------- */

msmt_conn *msmt_conn_new(msmt_ctx *ctx, const char *server_name)
{
    msmt_conn *conn = calloc(1, sizeof *conn);
    if (!conn) return NULL;
    conn->ctx = ctx;
    conn->ssl = SSL_new(ctx->ssl_ctx);
    BIO *in = BIO_new(BIO_s_mem());
    BIO *out = BIO_new(BIO_s_mem());
    if (!conn->ssl || !in || !out) {
        BIO_free(in);
        BIO_free(out);
        SSL_free(conn->ssl);
        free(conn);
        return NULL;
    }
    BIO_set_mem_eof_return(in, -1); /* an empty input buffer means "wait for more", not end of stream */
    SSL_set_bio(conn->ssl, in, out);
    SSL_set_app_data(conn->ssl, conn);

    if (ctx->is_server) {
        SSL_set_accept_state(conn->ssl);
    } else {
        SSL_set_connect_state(conn->ssl);
        if (server_name && *server_name
            && (!SSL_set_tlsext_host_name(conn->ssl, server_name) || !SSL_set1_host(conn->ssl, server_name))) {
            msmt_conn_free(conn);
            return NULL;
        }
        SSL_set_hostflags(conn->ssl, X509_CHECK_FLAG_NO_PARTIAL_WILDCARDS);
    }
    return conn;
}

void msmt_conn_free(msmt_conn *conn)
{
    if (!conn) return;
    SSL_free(conn->ssl);
    free(conn);
}

int msmt_conn_feed(msmt_conn *conn, const uint8_t *in, size_t len)
{
    size_t written;
    return BIO_write_ex(SSL_get_rbio(conn->ssl), in, len, &written) && written == len ? MSMT_OK : MSMT_ERROR;
}

int msmt_conn_handshake(msmt_conn *conn)
{
    if (SSL_is_init_finished(conn->ssl)) return MSMT_OK;
    begin(conn);
    int ret = SSL_do_handshake(conn->ssl);
    return ret == 1 ? MSMT_OK : status(conn, ret);
}

size_t msmt_conn_output_pending(msmt_conn *conn)
{
    return BIO_ctrl_pending(SSL_get_wbio(conn->ssl));
}

size_t msmt_conn_take_output(msmt_conn *conn, uint8_t *out, size_t len)
{
    size_t read = 0;
    if (msmt_conn_output_pending(conn) == 0 || !BIO_read_ex(SSL_get_wbio(conn->ssl), out, len, &read)) return 0;
    return read;
}

int msmt_conn_write(msmt_conn *conn, const uint8_t *data, size_t len)
{
    begin(conn);
    size_t written;
    /* The output BIO grows without bound, so a write always completes in one call. */
    int ret = SSL_write_ex(conn->ssl, data, len, &written);
    return ret == 1 ? MSMT_OK : status(conn, ret);
}

int msmt_conn_read(msmt_conn *conn, uint8_t *buf, size_t len, size_t *read)
{
    begin(conn);
    *read = 0;
    int ret = SSL_read_ex(conn->ssl, buf, len, read);
    if (ret == 1) return MSMT_OK;
    int result = status(conn, ret);
    /* OpenSSL answers a peer's KeyUpdate request only with our next write; answer it now instead. */
    if (result == MSMT_WANT_READ && SSL_get_key_update_type(conn->ssl) != SSL_KEY_UPDATE_NONE) {
        if (!SSL_key_update(conn->ssl, SSL_KEY_UPDATE_NOT_REQUESTED)) return fail(conn);
        ret = SSL_do_handshake(conn->ssl);
        if (ret != 1 && status(conn, ret) == MSMT_ERROR) return MSMT_ERROR;
    }
    return result;
}

int msmt_conn_key_update(msmt_conn *conn)
{
    begin(conn);
    if (!SSL_key_update(conn->ssl, SSL_KEY_UPDATE_REQUESTED)) return fail(conn);
    /* SSL_key_update only schedules the message; write it now rather than with the next record. */
    int ret = SSL_do_handshake(conn->ssl);
    return ret == 1 ? MSMT_OK : status(conn, ret);
}

int msmt_conn_shutdown(msmt_conn *conn)
{
    begin(conn);
    int ret = SSL_shutdown(conn->ssl);
    return ret >= 0 ? MSMT_OK : status(conn, ret);
}

int msmt_conn_peer_cert_der(msmt_conn *conn, uint8_t *buf, size_t len)
{
    X509 *cert = SSL_get1_peer_certificate(conn->ssl);
    if (!cert) return -1;
    int size = i2d_X509(cert, NULL);
    if (size > 0 && (size_t)size <= len) {
        unsigned char *p = buf;
        i2d_X509(cert, &p);
    } else {
        size = -1;
    }
    X509_free(cert);
    return size;
}

const char *msmt_conn_cipher_name(msmt_conn *conn)
{
    const SSL_CIPHER *cipher = SSL_get_current_cipher(conn->ssl);
    return cipher ? SSL_CIPHER_get_name(cipher) : "";
}

int msmt_conn_key_updates_received(msmt_conn *conn)
{
    return conn->key_updates_received;
}

size_t msmt_conn_error(msmt_conn *conn, char *buf, size_t len)
{
    if (!len) return 0;
    snprintf(buf, len, "%s", conn->error);
    return strlen(buf);
}

/* --- process-wide ------------------------------------------------------------------------------------ */

int msmt_fips_status(void)
{
    return OSSL_PROVIDER_available(NULL, "fips") && EVP_default_properties_is_fips_enabled(NULL);
}

const char *msmt_openssl_version(void)
{
    return OpenSSL_version(OPENSSL_VERSION_STRING);
}
