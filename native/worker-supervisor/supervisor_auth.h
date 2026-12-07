#ifndef HWT_SUPERVISOR_AUTH_H
#define HWT_SUPERVISOR_AUTH_H

#include <stdbool.h>
#include <stdint.h>

/* Fixed, private bootstrap messages. None selects a native process identity.
 * The control channel, accepted role ownership, fresh nonce leases and exact
 * kernel endpoint pair binding remain mandatory. These codec/proof functions
 * do not establish those facts or prevent replay of an already accepted role.
 * All pointers denote valid complete spans. Inputs stay immutable, and output
 * spans are disjoint from all inputs and one another for the whole call. */
enum hwt_auth_role { HWT_AUTH_STDIN = 1, HWT_AUTH_STDOUT = 2, HWT_AUTH_STDERR = 3, HWT_AUTH_MAILBOX = 4 };
enum hwt_auth_code { HWT_AUTH_OK, HWT_AUTH_INVALID, HWT_AUTH_PROOF_MISMATCH, HWT_AUTH_CRYPTO_FAILURE };
struct hwt_auth_result { enum hwt_auth_code code; uint64_t native_error; };
struct hwt_auth_hello { unsigned char bytes[64]; };
struct hwt_auth_message { unsigned char bytes[128]; };

/* OS randomness, no fallback. Caller preowns the secret/nonce buffer and its
 * original startup budget; a failed call zeroes output and grants no role. */
struct hwt_auth_result hwt_auth_random(unsigned char output[32]);
bool hwt_auth_hello(struct hwt_auth_hello *output, const unsigned char startup[16],
    enum hwt_auth_role role, const unsigned char client_nonce[32]);
struct hwt_auth_result hwt_auth_challenge(struct hwt_auth_message *output,
    const unsigned char key[32], const unsigned char expected_startup[16], enum hwt_auth_role expected_role,
    const struct hwt_auth_hello *hello, const unsigned char server_nonce[32]);
/* Parent verifies server proof BEFORE emitting any keyed client proof. The
 * secret is never a wire field. Valid output spans are zero on a refused proof
 * or crypto error. The proof/digest output overlap is checked and refused;
 * disjointness between every input and output remains a caller precondition.
 * Caller retains exact immutable hello/challenge/proof until original-control
 * ACK of this transcript digest; do not expose RPC/Start before that ACK. */
struct hwt_auth_result hwt_auth_client_proof(struct hwt_auth_message *output,
    unsigned char transcript_digest[32], const unsigned char key[32],
    const unsigned char expected_startup[16], enum hwt_auth_role expected_role,
    const struct hwt_auth_hello *hello, const struct hwt_auth_message *challenge);
struct hwt_auth_result hwt_auth_verify_client(unsigned char transcript_digest[32],
    const unsigned char key[32], const unsigned char expected_startup[16], enum hwt_auth_role expected_role,
    const struct hwt_auth_hello *hello, const struct hwt_auth_message *challenge,
    const struct hwt_auth_message *client_proof);

#endif
