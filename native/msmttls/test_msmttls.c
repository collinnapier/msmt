/* Native tests: two in-memory connections pumped against each other. Exit code = number of failures. */
#include "msmttls.h"

#include <openssl/evp.h>
#include <openssl/pem.h>
#include <openssl/x509v3.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static int failures;

#define CHECK(cond, ...) do { if (!(cond)) { failures++; printf("FAIL %s:%d: ", __FILE__, __LINE__); printf(__VA_ARGS__); printf("\n"); } } while (0)

typedef struct { char *cert; char *key; } pem_pair;

static char *bio_to_string(BIO *bio)
{
    char *data;
    long len = BIO_get_mem_data(bio, &data);
    char *copy = malloc((size_t)len + 1);
    memcpy(copy, data, (size_t)len);
    copy[len] = 0;
    BIO_free(bio);
    return copy;
}

static char *cert_pem(X509 *cert)
{
    BIO *bio = BIO_new(BIO_s_mem());
    PEM_write_bio_X509(bio, cert);
    return bio_to_string(bio);
}

static char *key_pem(EVP_PKEY *key)
{
    BIO *bio = BIO_new(BIO_s_mem());
    PEM_write_bio_PrivateKey(bio, key, NULL, NULL, 0, NULL, NULL);
    return bio_to_string(bio);
}

static void add_ext(X509 *cert, X509 *issuer, int nid, const char *value)
{
    X509V3_CTX v3;
    X509V3_set_ctx(&v3, issuer, cert, NULL, NULL, 0);
    X509_EXTENSION *ext = X509V3_EXT_conf_nid(NULL, &v3, nid, value);
    X509_add_ext(cert, ext, -1);
    X509_EXTENSION_free(ext);
}

/* Issues a certificate for subject_cn signed by issuer (self-signed when issuer is NULL). */
static X509 *issue(const char *subject_cn, EVP_PKEY *key, X509 *issuer, EVP_PKEY *issuer_key, int is_ca, long serial)
{
    X509 *cert = X509_new();
    X509_set_version(cert, 2);
    ASN1_INTEGER_set(X509_get_serialNumber(cert), serial);
    X509_gmtime_adj(X509_getm_notBefore(cert), -300);
    X509_gmtime_adj(X509_getm_notAfter(cert), 86400);
    X509_NAME *name = X509_get_subject_name(cert);
    X509_NAME_add_entry_by_txt(name, "CN", MBSTRING_ASC, (const unsigned char *)subject_cn, -1, -1, 0);
    X509_set_issuer_name(cert, issuer ? X509_get_subject_name(issuer) : name);
    X509_set_pubkey(cert, key);
    X509 *signer = issuer ? issuer : cert;
    add_ext(cert, signer, NID_basic_constraints, is_ca ? "critical,CA:TRUE" : "critical,CA:FALSE");
    if (is_ca) {
        add_ext(cert, signer, NID_key_usage, "critical,keyCertSign,cRLSign");
    } else {
        add_ext(cert, signer, NID_key_usage, "critical,digitalSignature,keyEncipherment");
        add_ext(cert, signer, NID_subject_alt_name, "DNS:localhost");
    }
    X509_sign(cert, issuer_key ? issuer_key : key, EVP_sha256());
    return cert;
}

static EVP_PKEY *rsa_key(void)
{
    return EVP_PKEY_Q_keygen(NULL, NULL, "RSA", (size_t)3072);
}

/* Moves bytes between the two connections until neither has output left. */
static void pump(msmt_conn *a, msmt_conn *b)
{
    uint8_t buf[65536];
    for (int moved = 1; moved;) {
        moved = 0;
        size_t n;
        while ((n = msmt_conn_take_output(a, buf, sizeof buf)) > 0) { msmt_conn_feed(b, buf, n); moved = 1; }
        while ((n = msmt_conn_take_output(b, buf, sizeof buf)) > 0) { msmt_conn_feed(a, buf, n); moved = 1; }
    }
}

/* Runs both handshakes to completion or failure; returns 1 if both finished. */
static int handshake(msmt_conn *client, msmt_conn *server)
{
    for (int round = 0; round < 20; round++) {
        int c = msmt_conn_handshake(client);
        int s = msmt_conn_handshake(server);
        pump(client, server);
        if (c == MSMT_ERROR || s == MSMT_ERROR) return 0;
        if (c == MSMT_OK && s == MSMT_OK) {
            /* the client finishes first; let the server process the final flight */
            if (msmt_conn_handshake(server) == MSMT_OK && msmt_conn_handshake(client) == MSMT_OK) return 1;
        }
    }
    return 0;
}

/* Reads exactly len bytes from conn, pumping as needed. */
static int read_exactly(msmt_conn *conn, msmt_conn *other, uint8_t *out, size_t len)
{
    size_t got = 0;
    for (int spins = 0; got < len && spins < 100000; spins++) {
        size_t n = 0;
        int rc = msmt_conn_read(conn, out + got, len - got, &n);
        if (rc == MSMT_ERROR || rc == MSMT_CLOSED) return 0;
        got += n;
        pump(conn, other);
    }
    return got == len;
}

int main(void)
{
    int fips = msmt_fips_status();
    printf("OpenSSL %s, FIPS %s\n", msmt_openssl_version(), fips ? "on" : "off");

    EVP_PKEY *ca_key = rsa_key(), *a_key = rsa_key(), *b_key = rsa_key(), *other_ca_key = rsa_key();
    X509 *ca = issue("Test CA", ca_key, NULL, NULL, 1, 1);
    X509 *other_ca = issue("Other CA", other_ca_key, NULL, NULL, 1, 2);
    X509 *a = issue("node-a", a_key, ca, ca_key, 0, 10);
    X509 *b = issue("node-b", b_key, ca, ca_key, 0, 11);
    char *ca_pem = cert_pem(ca), *other_ca_pem = cert_pem(other_ca);
    char err[512] = "";

    msmt_ctx *server_ctx = msmt_ctx_new(1, cert_pem(b), key_pem(b_key), ca_pem, NULL, 1, err, sizeof err);
    msmt_ctx *client_ctx = msmt_ctx_new(0, cert_pem(a), key_pem(a_key), ca_pem, NULL, 0, err, sizeof err);
    CHECK(server_ctx && client_ctx, "context creation: %s", err);
    if (!server_ctx || !client_ctx) return 1;

    /* Happy path: handshake, bulk data, key update, cipher. */
    {
        msmt_conn *client = msmt_conn_new(client_ctx, "localhost");
        msmt_conn *server = msmt_conn_new(server_ctx, NULL);
        int ok = handshake(client, server);
        char e[512] = "";
        if (!ok) { msmt_conn_error(client, e, sizeof e); if (!*e) msmt_conn_error(server, e, sizeof e); }
        CHECK(ok, "handshake: %s", e);
        if (ok) {
            const char *expected = fips ? "TLS_AES_256_GCM_SHA384" : "TLS_CHACHA20_POLY1305_SHA256";
            CHECK(strcmp(msmt_conn_cipher_name(client), expected) == 0, "cipher %s, expected %s", msmt_conn_cipher_name(client), expected);

            uint8_t der[8192];
            CHECK(msmt_conn_peer_cert_der(server, der, sizeof der) > 0, "server sees client certificate");
            CHECK(msmt_conn_peer_cert_der(client, der, sizeof der) > 0, "client sees server certificate");

            size_t size = 3 * 1024 * 1024;
            uint8_t *payload = malloc(size), *received = malloc(size);
            for (size_t i = 0; i < size; i++) payload[i] = (uint8_t)(i * 31);
            CHECK(msmt_conn_write(client, payload, size) == MSMT_OK, "write 3 MB");
            pump(client, server);
            CHECK(read_exactly(server, client, received, size) && memcmp(payload, received, size) == 0, "3 MB round trip");

            CHECK(msmt_conn_key_update(client) == MSMT_OK, "key update");
            CHECK(msmt_conn_write(client, (const uint8_t *)"after", 5) == MSMT_OK, "write after key update");
            pump(client, server);
            uint8_t five[5];
            CHECK(read_exactly(server, client, five, 5) && memcmp(five, "after", 5) == 0, "data after key update");
            CHECK(msmt_conn_key_updates_received(server) == 1, "server received %d key updates", msmt_conn_key_updates_received(server));
            CHECK(msmt_conn_write(server, (const uint8_t *)"back", 4) == MSMT_OK, "server write");
            pump(client, server);
            uint8_t four[4];
            CHECK(read_exactly(client, server, four, 4) && memcmp(four, "back", 4) == 0, "data back after key update");

            CHECK(msmt_conn_shutdown(client) == MSMT_OK, "shutdown");
            pump(client, server);
            size_t n = 0;
            CHECK(msmt_conn_read(server, four, 4, &n) == MSMT_CLOSED, "server sees close_notify");
            free(payload);
            free(received);
        }
        msmt_conn_free(client);
        msmt_conn_free(server);
    }

    /* Wrong server name: client rejects the server certificate. */
    {
        msmt_conn *client = msmt_conn_new(client_ctx, "wrong.example");
        msmt_conn *server = msmt_conn_new(server_ctx, NULL);
        CHECK(!handshake(client, server), "wrong server name must fail");
        char e[512] = "";
        msmt_conn_error(client, e, sizeof e);
        CHECK(strstr(e, "hostname mismatch") || strstr(e, "certificate verify failed"), "wrong-name reason: %s", e);
        msmt_conn_free(client);
        msmt_conn_free(server);
    }

    /* No SNI: server aborts. */
    {
        msmt_conn *client = msmt_conn_new(client_ctx, NULL);
        msmt_conn *server = msmt_conn_new(server_ctx, NULL);
        CHECK(!handshake(client, server), "missing SNI must fail");
        char e[512] = "";
        msmt_conn_error(server, e, sizeof e);
        CHECK(*e, "missing-SNI reason reported on the server");
        msmt_conn_free(client);
        msmt_conn_free(server);
    }

    /* Untrusted CA: the client trusts only another CA. */
    {
        msmt_ctx *distrustful = msmt_ctx_new(0, cert_pem(a), key_pem(a_key), other_ca_pem, NULL, 0, err, sizeof err);
        msmt_conn *client = msmt_conn_new(distrustful, "localhost");
        msmt_conn *server = msmt_conn_new(server_ctx, NULL);
        CHECK(!handshake(client, server), "untrusted CA must fail");
        msmt_conn_free(client);
        msmt_conn_free(server);
        msmt_ctx_free(distrustful);
    }

    msmt_ctx_free(client_ctx);
    msmt_ctx_free(server_ctx);
    printf("%s (%d failure%s)\n", failures ? "FAILED" : "PASS", failures, failures == 1 ? "" : "s");
    return failures;
}
