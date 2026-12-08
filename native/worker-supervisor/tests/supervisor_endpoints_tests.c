#ifndef _WIN32
#define _GNU_SOURCE
#endif
#include "../supervisor_endpoints.h"
#include "../supervisor_auth.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#ifdef _WIN32
#define _WIN32_WINNT 0x0A00
#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
#include <ws2tcpip.h>
typedef SOCKET test_socket;
typedef int test_length;
#define BAD_SOCKET INVALID_SOCKET
static uint64_t last_error(void) { return (uint64_t)WSAGetLastError(); }
#else
#include <errno.h>
#include <netinet/in.h>
#include <sys/socket.h>
#include <sys/time.h>
#include <unistd.h>
typedef int test_socket;
typedef socklen_t test_length;
#define BAD_SOCKET (-1)
static uint64_t last_error(void) { return (uint64_t)errno; }
#endif

#define CHECK(value) do { if (!(value)) { \
    fprintf(stderr, "%s:%d: %s (native=%llu)\n", __FILE__, __LINE__, #value, (unsigned long long)last_error()); exit(1); } } while (0)
struct tcp_pair { test_socket listener, client, server; };

static test_socket new_tcp(void)
{
#ifdef _WIN32
    test_socket value = WSASocketW(AF_INET, SOCK_STREAM, IPPROTO_TCP, NULL, 0, WSA_FLAG_NO_HANDLE_INHERIT);
#else
    test_socket value = socket(AF_INET, SOCK_STREAM | SOCK_CLOEXEC, IPPROTO_TCP);
#endif
    CHECK(value != BAD_SOCKET);
    int option = 0;
#ifdef _WIN32
    option = 1;
    CHECK(setsockopt(value, SOL_SOCKET, SO_EXCLUSIVEADDRUSE, (const char *)&option, sizeof(option)) == 0);
    test_length length = (test_length)sizeof(option);
    CHECK(getsockopt(value, SOL_SOCKET, SO_EXCLUSIVEADDRUSE, (char *)&option, &length) == 0 && option != 0);
    CHECK(getsockopt(value, SOL_SOCKET, SO_REUSEADDR, (char *)&option, &length) == 0 && option == 0);
#else
    CHECK(setsockopt(value, SOL_SOCKET, SO_REUSEADDR, &option, sizeof(option)) == 0);
    CHECK(setsockopt(value, SOL_SOCKET, SO_REUSEPORT, &option, sizeof(option)) == 0);
#endif
    return value;
}
static void close_socket(test_socket *slot)
{
    test_socket value = *slot; *slot = BAD_SOCKET;
    if (value == BAD_SOCKET) return;
#ifdef _WIN32
    CHECK(closesocket(value) == 0);
#else
    CHECK(close(value) == 0);
#endif
}
static void timeout(test_socket value)
{
#ifdef _WIN32
    DWORD milliseconds = 5000;
    CHECK(setsockopt(value, SOL_SOCKET, SO_RCVTIMEO, (const char *)&milliseconds, sizeof(milliseconds)) == 0);
    CHECK(setsockopt(value, SOL_SOCKET, SO_SNDTIMEO, (const char *)&milliseconds, sizeof(milliseconds)) == 0);
#else
    struct timeval seconds = { 5, 0 };
    CHECK(setsockopt(value, SOL_SOCKET, SO_RCVTIMEO, &seconds, sizeof(seconds)) == 0);
    CHECK(setsockopt(value, SOL_SOCKET, SO_SNDTIMEO, &seconds, sizeof(seconds)) == 0);
#endif
}
static struct tcp_pair connect_pair(void)
{
    struct tcp_pair pair = { new_tcp(), BAD_SOCKET, BAD_SOCKET };
    struct sockaddr_in address;
    memset(&address, 0, sizeof(address)); address.sin_family = AF_INET;
    address.sin_addr.s_addr = htonl(0x7F000001);
    CHECK(bind(pair.listener, (const struct sockaddr *)&address, sizeof(address)) == 0);
    CHECK(listen(pair.listener, 1) == 0);
    test_length bytes = (test_length)sizeof(address);
    CHECK(getsockname(pair.listener, (struct sockaddr *)&address, &bytes) == 0 && address.sin_port != 0);
    pair.client = new_tcp();
    struct sockaddr_in local = address; local.sin_port = 0;
    CHECK(bind(pair.client, (const struct sockaddr *)&local, sizeof(local)) == 0);
    CHECK(connect(pair.client, (const struct sockaddr *)&address, sizeof(address)) == 0);
#ifdef _WIN32
    pair.server = accept(pair.listener, NULL, NULL);
#else
    pair.server = accept4(pair.listener, NULL, NULL, SOCK_CLOEXEC);
#endif
    CHECK(pair.server != BAD_SOCKET);
    timeout(pair.client); timeout(pair.server); return pair;
}
static void close_pair(struct tcp_pair *pair)
{ close_socket(&pair->client); close_socket(&pair->server); close_socket(&pair->listener); }
static struct hwt_endpoint_pair capture(test_socket value)
{
    struct hwt_endpoint_pair result;
    CHECK(hwt_endpoints_capture(&result, (uintptr_t)value).code == HWT_ENDPOINT_OK);
    CHECK(hwt_endpoints_valid(&result)); return result;
}
static void send_bytes(test_socket socket, const void *bytes, size_t count)
{
    size_t offset = 0;
    while (offset < count) {
        int sent = (int)send(socket, (const char *)bytes + offset, (int)(count - offset), 0);
        CHECK(sent > 0); offset += (size_t)sent;
    }
}
static void receive_bytes(test_socket socket, void *bytes, size_t count)
{
    size_t offset = 0;
    while (offset < count) {
        int received = (int)recv(socket, (char *)bytes + offset, (int)(count - offset), 0);
        CHECK(received > 0); offset += (size_t)received;
    }
}

static void real_direct_tcp_pair(void)
{
    struct tcp_pair pair = connect_pair();
    struct hwt_endpoint_pair root = capture(pair.client), native = capture(pair.server);
    CHECK(root.transport == HWT_ENDPOINT_TCP4 && root.local_bytes == 6 && root.peer_bytes == 6);
    CHECK(hwt_endpoints_reversed_equal(&root, &native));
    CHECK(!hwt_endpoints_reversed_equal(&root, &root));
    CHECK(root.local[0] == 127 && root.peer[0] == 127);
    close_pair(&pair);
}

static void invalid_or_changed_canonical_facts(void)
{
    struct tcp_pair pair = connect_pair();
    struct hwt_endpoint_pair root = capture(pair.client), native = capture(pair.server), changed = native;
    changed.peer[4] ^= 1; CHECK(!hwt_endpoints_reversed_equal(&root, &changed));
    changed = native; changed.peer_bytes = 5; CHECK(!hwt_endpoints_valid(&changed));
    changed = native; changed.local[0] = 0; CHECK(!hwt_endpoints_valid(&changed));
    changed = native; changed.local[127] = 1; CHECK(!hwt_endpoints_valid(&changed));
    changed = native; memcpy(changed.peer, changed.local, sizeof(changed.peer));
    CHECK(!hwt_endpoints_valid(&changed));
    changed = native; changed.network_namespace_cookie ^= 1;
    CHECK(!hwt_endpoints_reversed_equal(&root, &changed));
    changed = native; changed.transport = (enum hwt_endpoint_transport)9; CHECK(!hwt_endpoints_valid(&changed));
    CHECK(!hwt_endpoints_valid(NULL) && !hwt_endpoints_reversed_equal(&root, NULL));
    CHECK(hwt_endpoints_capture(NULL, (uintptr_t)pair.client).code == HWT_ENDPOINT_INVALID);
    CHECK(hwt_endpoints_capture(&changed, UINTPTR_MAX).code == HWT_ENDPOINT_INVALID);
    CHECK(changed.local_bytes == 0 && changed.peer_bytes == 0);
    close_pair(&pair);
}

static void unconnected_socket_is_not_a_pair(void)
{
    test_socket value = new_tcp();
    struct hwt_endpoint_pair result;
    CHECK(hwt_endpoints_capture(&result, (uintptr_t)value).code == HWT_ENDPOINT_KERNEL_FAILURE);
    CHECK(result.local_bytes == 0 && result.peer_bytes == 0);
    close_socket(&value);
}

static void occupied_tcp_listener_cannot_be_rebound(void)
{
    struct tcp_pair pair = connect_pair();
    struct sockaddr_in address; test_length length = (test_length)sizeof(address);
    CHECK(getsockname(pair.listener, (struct sockaddr *)&address, &length) == 0);
#ifdef _WIN32
    test_socket replacement = WSASocketW(AF_INET, SOCK_STREAM, IPPROTO_TCP, NULL, 0, WSA_FLAG_NO_HANDLE_INHERIT);
#else
    test_socket replacement = socket(AF_INET, SOCK_STREAM | SOCK_CLOEXEC, IPPROTO_TCP);
#endif
    CHECK(replacement != BAD_SOCKET);
    int reuse = 1;
    CHECK(setsockopt(replacement, SOL_SOCKET, SO_REUSEADDR, (const char *)&reuse, sizeof(reuse)) == 0);
#ifndef _WIN32
    CHECK(setsockopt(replacement, SOL_SOCKET, SO_REUSEPORT, &reuse, sizeof(reuse)) == 0);
#endif
    CHECK(bind(replacement, (const struct sockaddr *)&address, sizeof(address)) != 0);
    close_socket(&replacement); close_pair(&pair);
}

static void byte_proxy(test_socket source, test_socket destination, size_t count)
{
    unsigned char bytes[128]; CHECK(count <= sizeof(bytes));
    receive_bytes(source, bytes, count); send_bytes(destination, bytes, count);
}
static void genuine_mutual_proof_relay_has_different_endpoints(void)
{
    struct tcp_pair frontend = connect_pair(), backend = connect_pair();
    unsigned char startup[16] = { 1 }, key[32] = { 2 }, client_nonce[32] = { 3 }, server_nonce[32] = { 4 };
    unsigned char root_digest[32], native_digest[32];
    struct hwt_auth_hello hello, native_hello;
    struct hwt_auth_message challenge, root_challenge, proof, native_proof;
    CHECK(hwt_auth_hello(&hello, startup, HWT_AUTH_STDOUT, client_nonce));
    send_bytes(frontend.client, &hello, sizeof(hello));
    byte_proxy(frontend.server, backend.client, sizeof(hello));
    receive_bytes(backend.server, &native_hello, sizeof(native_hello));
    CHECK(hwt_auth_challenge(&challenge, key, startup, HWT_AUTH_STDOUT, &native_hello, server_nonce).code == HWT_AUTH_OK);
    send_bytes(backend.server, &challenge, sizeof(challenge));
    byte_proxy(backend.client, frontend.server, sizeof(challenge));
    receive_bytes(frontend.client, &root_challenge, sizeof(root_challenge));
    CHECK(hwt_auth_client_proof(&proof, root_digest, key, startup, HWT_AUTH_STDOUT, &hello, &root_challenge).code == HWT_AUTH_OK);
    send_bytes(frontend.client, &proof, sizeof(proof));
    byte_proxy(frontend.server, backend.client, sizeof(proof));
    receive_bytes(backend.server, &native_proof, sizeof(native_proof));
    CHECK(hwt_auth_verify_client(native_digest, key, startup, HWT_AUTH_STDOUT,
        &native_hello, &challenge, &native_proof).code == HWT_AUTH_OK);
    CHECK(memcmp(root_digest, native_digest, 32) == 0);
    struct hwt_endpoint_pair root = capture(frontend.client), native = capture(backend.server);
    CHECK(!hwt_endpoints_reversed_equal(&root, &native));
    /* No capability-send API exists in this primitive. This establishes actual
     * relay mismatch, not production zero-SCM/Start/admission proof. */
    close_pair(&frontend); close_pair(&backend);
}

extern void hwt_endpoints_platform_tests(void);
int main(void)
{
#ifdef _WIN32
    WSADATA data;
    CHECK(WSAStartup(MAKEWORD(2, 2), &data) == 0);
#endif
    real_direct_tcp_pair(); puts("PASS endpoints-01");
    invalid_or_changed_canonical_facts(); puts("PASS endpoints-02");
    unconnected_socket_is_not_a_pair(); puts("PASS endpoints-03");
    occupied_tcp_listener_cannot_be_rebound(); puts("PASS endpoints-04");
    genuine_mutual_proof_relay_has_different_endpoints(); puts("PASS endpoints-05");
    hwt_endpoints_platform_tests(); puts("PASS endpoints-06");
#ifdef _WIN32
    CHECK(WSACleanup() == 0);
#endif
    return 0;
}
