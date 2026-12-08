#include "../supervisor_auth.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define CHECK(value) do { if (!(value)) { \
    fprintf(stderr, "%s:%d: %s\n", __FILE__, __LINE__, #value); exit(1); } } while (0)

struct fixture {
    unsigned char key[32], startup[16], client_nonce[32], server_nonce[32];
    struct hwt_auth_hello hello;
    struct hwt_auth_message challenge, proof;
    unsigned char digest[32];
};
static bool zero(const void *value, size_t length)
{
    const unsigned char *bytes = value;
    for (size_t index = 0; index < length; ++index) if (bytes[index] != 0) return false;
    return true;
}
static void reset(struct fixture *fixture)
{
    memset(fixture, 0, sizeof(*fixture));
    for (unsigned index = 0; index < 32; ++index) {
        fixture->key[index] = (unsigned char)index;
        fixture->client_nonce[index] = (unsigned char)(index + 32);
        fixture->server_nonce[index] = (unsigned char)(index + 64);
        if (index < 16) fixture->startup[index] = (unsigned char)(index + 160);
    }
    CHECK(hwt_auth_hello(&fixture->hello, fixture->startup, HWT_AUTH_STDOUT, fixture->client_nonce));
    CHECK(hwt_auth_challenge(&fixture->challenge, fixture->key, fixture->startup, HWT_AUTH_STDOUT,
        &fixture->hello, fixture->server_nonce).code == HWT_AUTH_OK);
    CHECK(hwt_auth_client_proof(&fixture->proof, fixture->digest, fixture->key, fixture->startup, HWT_AUTH_STDOUT,
        &fixture->hello, &fixture->challenge).code == HWT_AUTH_OK);
}
static void expected_hex(const unsigned char actual[32], const char *expected)
{
    CHECK(strlen(expected) == 64);
    for (unsigned index = 0; index < 32; ++index) {
        unsigned value = 0;
        for (unsigned digit = 0; digit < 2; ++digit) {
            unsigned char character = (unsigned char)expected[index * 2 + digit];
            CHECK((character >= '0' && character <= '9') || (character >= 'a' && character <= 'f'));
            value = value * 16 + (character <= '9' ? (unsigned)(character - '0') : (unsigned)(character - 'a' + 10));
        }
        CHECK(actual[index] == value);
    }
}
static void public_vector(const char *name, const unsigned char value[32])
{
    printf("VECTOR %s ", name);
    for (unsigned index = 0; index < 32; ++index) printf("%02x", value[index]);
    putchar('\n');
}

static void independently_calculated_golden_vectors(void)
{
    struct fixture fixture; reset(&fixture);
    expected_hex(fixture.challenge.bytes + 96, "1127b40eb239ccd8304355a4d00a1463f2367e55a32579e75970810c42d374fb");
    expected_hex(fixture.proof.bytes + 96, "34a80fd86b3e80ae4a705a655c18355f3465682cd630f45eb33c3efb4c327341");
    expected_hex(fixture.digest, "2f0861aa9e2c1d29c5ab0119f2206ddd1e75347161c602984045368405a69fcb");
    /* These are public fixed test-vector hashes, never actual startup secrets. */
    public_vector("server", fixture.challenge.bytes + 96);
    public_vector("client", fixture.proof.bytes + 96);
    public_vector("transcript", fixture.digest);
    unsigned char native_digest[32];
    CHECK(hwt_auth_verify_client(native_digest, fixture.key, fixture.startup, HWT_AUTH_STDOUT,
        &fixture.hello, &fixture.challenge, &fixture.proof).code == HWT_AUTH_OK);
    CHECK(memcmp(native_digest, fixture.digest, 32) == 0);
    CHECK(memcmp(fixture.hello.bytes, "HWTIOH01", 8) == 0);
    CHECK(fixture.hello.bytes[8] == 1 && fixture.hello.bytes[12] == HWT_AUTH_STDOUT);
    CHECK(memcmp(fixture.hello.bytes + 16, fixture.startup, 16) == 0);
    CHECK(memcmp(fixture.hello.bytes + 32, fixture.client_nonce, 32) == 0);
}

static void every_hello_and_challenge_byte_is_bound(void)
{
    struct fixture fixture; reset(&fixture);
    struct hwt_auth_message output;
    unsigned char digest[32];
    for (unsigned index = 0; index < sizeof(fixture.hello.bytes); ++index) {
        struct hwt_auth_hello changed = fixture.hello; changed.bytes[index] ^= 1;
        memset(&output, 0xCC, sizeof(output)); memset(digest, 0xCC, sizeof(digest));
        CHECK(hwt_auth_client_proof(&output, digest, fixture.key, fixture.startup, HWT_AUTH_STDOUT,
            &changed, &fixture.challenge).code != HWT_AUTH_OK);
        CHECK(zero(&output, sizeof(output)) && zero(digest, sizeof(digest)));
    }
    for (unsigned index = 0; index < sizeof(fixture.challenge.bytes); ++index) {
        struct hwt_auth_message changed = fixture.challenge; changed.bytes[index] ^= 1;
        memset(&output, 0xCC, sizeof(output)); memset(digest, 0xCC, sizeof(digest));
        CHECK(hwt_auth_client_proof(&output, digest, fixture.key, fixture.startup, HWT_AUTH_STDOUT,
            &fixture.hello, &changed).code != HWT_AUTH_OK);
        CHECK(zero(&output, sizeof(output)) && zero(digest, sizeof(digest)));
    }
}

static void every_client_proof_byte_is_bound(void)
{
    struct fixture fixture; reset(&fixture);
    unsigned char digest[32];
    for (unsigned index = 0; index < sizeof(fixture.proof.bytes); ++index) {
        struct hwt_auth_message changed = fixture.proof; changed.bytes[index] ^= 1;
        memset(digest, 0xCC, sizeof(digest));
        CHECK(hwt_auth_verify_client(digest, fixture.key, fixture.startup, HWT_AUTH_STDOUT,
            &fixture.hello, &fixture.challenge, &changed).code != HWT_AUTH_OK);
        CHECK(zero(digest, sizeof(digest)));
    }
}

static void role_startup_key_and_reflection_mismatches(void)
{
    struct fixture fixture; reset(&fixture);
    struct hwt_auth_message output;
    unsigned char digest[32], other_key[32], other_startup[16];
    memcpy(other_key, fixture.key, 32); other_key[3] ^= 1;
    memcpy(other_startup, fixture.startup, 16); other_startup[3] ^= 1;
    CHECK(hwt_auth_client_proof(&output, digest, other_key, fixture.startup, HWT_AUTH_STDOUT,
        &fixture.hello, &fixture.challenge).code == HWT_AUTH_PROOF_MISMATCH);
    CHECK(zero(&output, sizeof(output)) && zero(digest, 32));
    CHECK(hwt_auth_client_proof(&output, digest, fixture.key, other_startup, HWT_AUTH_STDOUT,
        &fixture.hello, &fixture.challenge).code == HWT_AUTH_INVALID);
    CHECK(hwt_auth_verify_client(digest, fixture.key, fixture.startup, HWT_AUTH_STDOUT,
        &fixture.hello, &fixture.challenge, &fixture.challenge).code == HWT_AUTH_INVALID);
    for (int role = -1; role <= 5; ++role) {
        if (role == HWT_AUTH_STDOUT) continue;
        CHECK(hwt_auth_client_proof(&output, digest, fixture.key, fixture.startup, (enum hwt_auth_role)role,
            &fixture.hello, &fixture.challenge).code == HWT_AUTH_INVALID);
        CHECK(zero(&output, sizeof(output)) && zero(digest, 32));
    }
}

static void changed_nonce_does_not_reuse_old_proof(void)
{
    struct fixture fixture; reset(&fixture);
    struct hwt_auth_message new_challenge, new_proof;
    unsigned char new_digest[32], native_digest[32];
    fixture.server_nonce[3] ^= 1;
    CHECK(hwt_auth_challenge(&new_challenge, fixture.key, fixture.startup, HWT_AUTH_STDOUT,
        &fixture.hello, fixture.server_nonce).code == HWT_AUTH_OK);
    CHECK(hwt_auth_verify_client(native_digest, fixture.key, fixture.startup, HWT_AUTH_STDOUT,
        &fixture.hello, &new_challenge, &fixture.proof).code == HWT_AUTH_INVALID);
    CHECK(zero(native_digest, 32));
    CHECK(hwt_auth_client_proof(&new_proof, new_digest, fixture.key, fixture.startup, HWT_AUTH_STDOUT,
        &fixture.hello, &new_challenge).code == HWT_AUTH_OK);
    CHECK(hwt_auth_verify_client(native_digest, fixture.key, fixture.startup, HWT_AUTH_STDOUT,
        &fixture.hello, &new_challenge, &new_proof).code == HWT_AUTH_OK);
    CHECK(memcmp(new_digest, native_digest, 32) == 0 && memcmp(new_digest, fixture.digest, 32) != 0);
    /* Crypto alone deliberately accepts the exact same valid proof again.
     * One-use role/socket claim and endpoint-pair ACK are independent required
     * state. Never advertise these stateless functions as replay protection. */
    CHECK(hwt_auth_verify_client(native_digest, fixture.key, fixture.startup, HWT_AUTH_STDOUT,
        &fixture.hello, &new_challenge, &new_proof).code == HWT_AUTH_OK);
}

static void invalid_arguments_and_real_os_randomness(void)
{
    struct fixture fixture; reset(&fixture);
    struct hwt_auth_message output;
    unsigned char digest[32], empty[32] = { 0 };
    CHECK(hwt_auth_random(NULL).code == HWT_AUTH_INVALID);
    CHECK(!hwt_auth_hello(NULL, fixture.startup, HWT_AUTH_STDOUT, fixture.client_nonce));
    CHECK(!hwt_auth_hello(&fixture.hello, fixture.startup, HWT_AUTH_STDOUT, empty));
    CHECK(zero(&fixture.hello, sizeof(fixture.hello)));
    CHECK(hwt_auth_challenge(&output, empty, fixture.startup, HWT_AUTH_STDOUT,
        &fixture.hello, fixture.server_nonce).code == HWT_AUTH_INVALID);
    CHECK(zero(&output, sizeof(output)));
    reset(&fixture);
    memset(digest, 0xCC, 32);
    CHECK(hwt_auth_client_proof(NULL, digest, fixture.key, fixture.startup, HWT_AUTH_STDOUT,
        &fixture.hello, &fixture.challenge).code == HWT_AUTH_INVALID && zero(digest, 32));
    CHECK(hwt_auth_client_proof(&output, NULL, fixture.key, fixture.startup, HWT_AUTH_STDOUT,
        &fixture.hello, &fixture.challenge).code == HWT_AUTH_INVALID && zero(&output, sizeof(output)));
    CHECK(hwt_auth_client_proof(&output, output.bytes + 96, fixture.key, fixture.startup, HWT_AUTH_STDOUT,
        &fixture.hello, &fixture.challenge).code == HWT_AUTH_INVALID);
    CHECK(hwt_auth_random(digest).code == HWT_AUTH_OK && !zero(digest, 32));
}

extern void hwt_auth_platform_test(void);
int main(void)
{
    independently_calculated_golden_vectors(); puts("PASS auth-01");
    every_hello_and_challenge_byte_is_bound(); puts("PASS auth-02");
    every_client_proof_byte_is_bound(); puts("PASS auth-03");
    role_startup_key_and_reflection_mismatches(); puts("PASS auth-04");
    changed_nonce_does_not_reuse_old_proof(); puts("PASS auth-05");
    invalid_arguments_and_real_os_randomness(); puts("PASS auth-06");
    hwt_auth_platform_test(); puts("PASS auth-07");
    return 0;
}
