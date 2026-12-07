#ifndef _WIN32
#define _GNU_SOURCE
#endif
#include "supervisor_auth.h"
#include <stddef.h>
#include <string.h>

#ifdef _WIN32
#define _WIN32_WINNT 0x0A00
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <bcrypt.h>
#pragma comment(lib, "bcrypt.lib")
#else
#include <errno.h>
#include <openssl/crypto.h>
#include <openssl/err.h>
#include <openssl/evp.h>
#include <sys/random.h>
#include <sys/syscall.h>
#include <unistd.h>
#if !defined(__linux__) || !defined(__x86_64__) || OPENSSL_VERSION_MAJOR < 3
#error This backend requires Linux x64 with OpenSSL 3.
#endif
#endif

_Static_assert(sizeof(struct hwt_auth_hello) == 64, "Hello wire extent");
_Static_assert(sizeof(struct hwt_auth_message) == 128, "Proof wire extent");
static const unsigned char hello_magic[8] = { 'H', 'W', 'T', 'I', 'O', 'H', '0', '1' };
static const unsigned char server_magic[8] = { 'H', 'W', 'T', 'I', 'O', 'S', '0', '1' };
static const unsigned char client_magic[8] = { 'H', 'W', 'T', 'I', 'O', 'C', '0', '1' };
static const unsigned char server_domain[16] = { 'H', 'W', 'T', '-', 'I', 'O', '-', 'S', 'E', 'R', 'V', 'E', 'R', 1, 0, 0 };
static const unsigned char client_domain[16] = { 'H', 'W', 'T', '-', 'I', 'O', '-', 'C', 'L', 'I', 'E', 'N', 'T', 1, 0, 0 };
static const struct hwt_auth_result okay = { HWT_AUTH_OK, 0 }, invalid = { HWT_AUTH_INVALID, 0 }, mismatch = { HWT_AUTH_PROOF_MISMATCH, 0 };

static void erase(void *bytes, size_t length)
{
#ifdef _WIN32
    SecureZeroMemory(bytes, length);
#else
    OPENSSL_cleanse(bytes, length);
#endif
}
static bool nonzero(const unsigned char *bytes, size_t length)
{
    if (bytes == NULL) return false;
    unsigned char value = 0;
    for (size_t index = 0; index < length; ++index) value |= bytes[index];
    return value != 0;
}
static bool equal32(const unsigned char *left, const unsigned char *right)
{
    /* Fixed 32-byte proof comparison, without an early-out. Platform crypto
     * implements HMAC/SHA; no cryptographic primitive is implemented here. */
#ifdef _WIN32
    volatile unsigned char difference = 0;
    for (unsigned index = 0; index < 32; ++index)
        difference = (unsigned char)(difference | (left[index] ^ right[index]));
    return difference == 0;
#else
    return CRYPTO_memcmp(left, right, 32) == 0;
#endif
}
static bool valid_role(enum hwt_auth_role role)
{ return role >= HWT_AUTH_STDIN && role <= HWT_AUTH_MAILBOX; }

static struct hwt_auth_result hash(const unsigned char *data, size_t length,
    const unsigned char *key, unsigned char output[32])
{
#ifdef _WIN32
    if (length > UINT32_MAX) return invalid;
    /* Windows 10 algorithm pseudo-handles have no per-call owned handle to
     * leak or ambiguously close. BCryptHash owns its temporary internal state. */
    NTSTATUS status = BCryptHash(key == NULL ? BCRYPT_SHA256_ALG_HANDLE : BCRYPT_HMAC_SHA256_ALG_HANDLE,
        (PUCHAR)key, key == NULL ? 0 : 32, (PUCHAR)data, (ULONG)length, output, 32);
    if (status >= 0) return okay;
    erase(output, 32);
    return (struct hwt_auth_result) { HWT_AUTH_CRYPTO_FAILURE, (uint32_t)status };
#else
    ERR_clear_error();
    /* This process contains only trusted supervisor code. Suppress OpenSSL
     * configuration/provider/engine loading before its first crypto use. */
    if (OPENSSL_init_crypto(OPENSSL_INIT_NO_LOAD_CONFIG, NULL) != 1) {
        erase(output, 32);
        return (struct hwt_auth_result) { HWT_AUTH_CRYPTO_FAILURE, ERR_get_error() };
    }
    size_t written = 0;
    bool success = key == NULL
        ? EVP_Q_digest(NULL, "SHA256", "provider=default", data, length, output, &written) == 1
        : EVP_Q_mac(NULL, "HMAC", "provider=default", "SHA256", NULL, key, 32, data, length, output, 32, &written) != NULL;
    if (success && written == 32) return okay;
    uint64_t error = ERR_get_error();
    erase(output, 32);
    return (struct hwt_auth_result) { HWT_AUTH_CRYPTO_FAILURE, error };
#endif
}

struct hwt_auth_result hwt_auth_random(unsigned char output[32])
{
    if (output == NULL) return invalid;
#ifdef _WIN32
    NTSTATUS status = BCryptGenRandom(NULL, output, 32, BCRYPT_USE_SYSTEM_PREFERRED_RNG);
    if (status >= 0 && nonzero(output, 32)) return okay;
    erase(output, 32);
    return (struct hwt_auth_result) { HWT_AUTH_CRYPTO_FAILURE, (uint32_t)status };
#else
    size_t offset = 0;
    unsigned attempts = 0;
    int last_error = EIO;
    while (offset < 32 && attempts++ < 32) {
        ssize_t count = syscall(SYS_getrandom, output + offset, 32 - offset, GRND_NONBLOCK);
        if (count > 0) { offset += (size_t)count; continue; }
        if (count < 0 && errno == EINTR) { last_error = EINTR; continue; }
        uint64_t error = count < 0 ? (uint64_t)errno : (uint64_t)EIO;
        erase(output, 32);
        return (struct hwt_auth_result) { HWT_AUTH_CRYPTO_FAILURE, error };
    }
    if (offset == 32 && nonzero(output, 32)) return okay;
    erase(output, 32);
    return (struct hwt_auth_result) { HWT_AUTH_CRYPTO_FAILURE, offset < 32 ? (uint64_t)last_error : EIO };
#endif
}

static void header(unsigned char *output, const unsigned char magic[8], const unsigned char startup[16], enum hwt_auth_role role)
{
    memcpy(output, magic, 8);
    output[8] = 1; output[9] = output[10] = output[11] = 0;
    output[12] = (unsigned char)role; output[13] = output[14] = output[15] = 0;
    memcpy(output + 16, startup, 16);
}
static bool matches_header(const unsigned char *message, const unsigned char magic[8],
    const unsigned char startup[16], enum hwt_auth_role role)
{
    return message != NULL && valid_role(role) && nonzero(startup, 16)
        && memcmp(message, magic, 8) == 0 && message[8] == 1 && message[9] == 0 && message[10] == 0 && message[11] == 0
        && message[12] == (unsigned char)role && message[13] == 0 && message[14] == 0 && message[15] == 0
        && memcmp(message + 16, startup, 16) == 0;
}
bool hwt_auth_hello(struct hwt_auth_hello *output, const unsigned char startup[16],
    enum hwt_auth_role role, const unsigned char nonce[32])
{
    if (output == NULL) return false;
    if (!nonzero(startup, 16) || !valid_role(role) || !nonzero(nonce, 32)) { erase(output, sizeof(*output)); return false; }
    /* Build the complete frame privately before publishing valid output. */
    struct hwt_auth_hello prepared;
    header(prepared.bytes, hello_magic, startup, role); memcpy(prepared.bytes + 32, nonce, 32);
    *output = prepared; return true;
}

static struct hwt_auth_result proof_mac(const unsigned char domain[16], const unsigned char key[32],
    const unsigned char *challenge, unsigned char output[32])
{
    unsigned char signed_data[104];
    memcpy(signed_data, domain, 16); memcpy(signed_data + 16, challenge + 8, 88);
    struct hwt_auth_result result = hash(signed_data, sizeof(signed_data), key, output);
    erase(signed_data, sizeof(signed_data)); return result;
}

struct hwt_auth_result hwt_auth_challenge(struct hwt_auth_message *output,
    const unsigned char key[32], const unsigned char startup[16], enum hwt_auth_role role,
    const struct hwt_auth_hello *hello, const unsigned char server_nonce[32])
{
    if (output == NULL) return invalid;
    if (hello == NULL || !nonzero(key, 32) || !nonzero(server_nonce, 32)
        || !matches_header(hello->bytes, hello_magic, startup, role) || !nonzero(hello->bytes + 32, 32)) {
        erase(output, sizeof(*output)); return invalid;
    }
    struct hwt_auth_message prepared;
    header(prepared.bytes, server_magic, startup, role);
    memcpy(prepared.bytes + 32, hello->bytes + 32, 32); memcpy(prepared.bytes + 64, server_nonce, 32);
    struct hwt_auth_result result = proof_mac(server_domain, key, prepared.bytes, prepared.bytes + 96);
    if (result.code == HWT_AUTH_OK) *output = prepared; else erase(output, sizeof(*output));
    erase(&prepared, sizeof(prepared)); return result;
}

static struct hwt_auth_result verify_server(const unsigned char key[32], const unsigned char startup[16],
    enum hwt_auth_role role, const struct hwt_auth_hello *hello, const struct hwt_auth_message *challenge)
{
    if (!nonzero(key, 32) || hello == NULL || challenge == NULL
        || !matches_header(hello->bytes, hello_magic, startup, role) || !nonzero(hello->bytes + 32, 32)
        || !matches_header(challenge->bytes, server_magic, startup, role)
        || !equal32(hello->bytes + 32, challenge->bytes + 32) || !nonzero(challenge->bytes + 64, 32)) return invalid;
    unsigned char expected[32];
    struct hwt_auth_result result = proof_mac(server_domain, key, challenge->bytes, expected);
    if (result.code == HWT_AUTH_OK && !equal32(expected, challenge->bytes + 96)) result = mismatch;
    erase(expected, sizeof(expected)); return result;
}
static struct hwt_auth_result transcript(const struct hwt_auth_hello *hello,
    const struct hwt_auth_message *challenge, const struct hwt_auth_message *proof, unsigned char output[32])
{
    unsigned char bytes[320];
    memcpy(bytes, hello->bytes, 64); memcpy(bytes + 64, challenge->bytes, 128); memcpy(bytes + 192, proof->bytes, 128);
    struct hwt_auth_result result = hash(bytes, sizeof(bytes), NULL, output);
    erase(bytes, sizeof(bytes)); return result;
}
static bool outputs_overlap(const struct hwt_auth_message *message, const unsigned char *digest)
{
    uintptr_t first = (uintptr_t)message, second = (uintptr_t)digest;
    return first <= second ? second - first < sizeof(*message) : first - second < 32;
}

struct hwt_auth_result hwt_auth_client_proof(struct hwt_auth_message *output,
    unsigned char digest[32], const unsigned char key[32], const unsigned char startup[16], enum hwt_auth_role role,
    const struct hwt_auth_hello *hello, const struct hwt_auth_message *challenge)
{
    if (output == NULL || digest == NULL) {
        if (output != NULL) erase(output, sizeof(*output));
        if (digest != NULL) erase(digest, 32);
        return invalid;
    }
    if (outputs_overlap(output, digest)) return invalid;
    struct hwt_auth_result result = verify_server(key, startup, role, hello, challenge);
    if (result.code != HWT_AUTH_OK) { erase(output, sizeof(*output)); erase(digest, 32); return result; }
    struct hwt_auth_message prepared;
    header(prepared.bytes, client_magic, startup, role); memcpy(prepared.bytes + 32, challenge->bytes + 32, 64);
    result = proof_mac(client_domain, key, prepared.bytes, prepared.bytes + 96);
    unsigned char prepared_digest[32];
    if (result.code == HWT_AUTH_OK) result = transcript(hello, challenge, &prepared, prepared_digest);
    if (result.code == HWT_AUTH_OK) { *output = prepared; memcpy(digest, prepared_digest, 32); }
    else { erase(output, sizeof(*output)); erase(digest, 32); }
    erase(&prepared, sizeof(prepared)); erase(prepared_digest, sizeof(prepared_digest)); return result;
}

struct hwt_auth_result hwt_auth_verify_client(unsigned char digest[32], const unsigned char key[32],
    const unsigned char startup[16], enum hwt_auth_role role, const struct hwt_auth_hello *hello,
    const struct hwt_auth_message *challenge, const struct hwt_auth_message *client_proof)
{
    if (digest == NULL) return invalid;
    struct hwt_auth_result result = verify_server(key, startup, role, hello, challenge);
    if (result.code != HWT_AUTH_OK) { erase(digest, 32); return result; }
    if (client_proof == NULL || !matches_header(client_proof->bytes, client_magic, startup, role)
        || !equal32(client_proof->bytes + 32, challenge->bytes + 32)
        || !equal32(client_proof->bytes + 64, challenge->bytes + 64)) { erase(digest, 32); return invalid; }
    unsigned char expected[32];
    result = proof_mac(client_domain, key, client_proof->bytes, expected);
    if (result.code == HWT_AUTH_OK && !equal32(expected, client_proof->bytes + 96)) result = mismatch;
    erase(expected, sizeof(expected));
    if (result.code == HWT_AUTH_OK) result = transcript(hello, challenge, client_proof, digest);
    else erase(digest, 32);
    return result;
}
