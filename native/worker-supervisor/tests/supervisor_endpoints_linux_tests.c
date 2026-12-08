#define _GNU_SOURCE
#include "../supervisor_endpoints.h"
#include "../supervisor_auth.h"
#include <errno.h>
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/un.h>
#include <unistd.h>

#define CHECK(value) do { if (!(value)) { \
    fprintf(stderr, "%s:%d: %s (errno=%d)\n", __FILE__, __LINE__, #value, errno); exit(1); } } while (0)

static struct sockaddr_un fresh_address(void)
{
    struct sockaddr_un address;
    memset(&address, 0, sizeof(address)); address.sun_family = AF_UNIX;
    CHECK(hwt_auth_random((unsigned char *)address.sun_path + 1).code == HWT_AUTH_OK);
    return address;
}
void hwt_endpoints_platform_tests(void)
{
    struct sockaddr_un server_address = fresh_address(), client_address = fresh_address();
    socklen_t size = (socklen_t)(offsetof(struct sockaddr_un, sun_path) + 33);
    int listener = socket(AF_UNIX, SOCK_SEQPACKET | SOCK_CLOEXEC, 0);
    int client = socket(AF_UNIX, SOCK_SEQPACKET | SOCK_CLOEXEC, 0);
    CHECK(listener >= 0 && client >= 0);
    CHECK(bind(listener, (const struct sockaddr *)&server_address, size) == 0 && listen(listener, 1) == 0);
    CHECK(bind(client, (const struct sockaddr *)&client_address, size) == 0);
    CHECK(connect(client, (const struct sockaddr *)&server_address, size) == 0);
    int accepted = accept4(listener, NULL, NULL, SOCK_CLOEXEC); CHECK(accepted >= 0);
    struct hwt_endpoint_pair root, native, changed;
    CHECK(hwt_endpoints_capture(&root, (uintptr_t)accepted).code == HWT_ENDPOINT_OK);
    CHECK(hwt_endpoints_capture(&native, (uintptr_t)client).code == HWT_ENDPOINT_OK);
    CHECK(root.transport == HWT_ENDPOINT_UNIX_SEQPACKET && root.local_bytes == 35 && root.peer_bytes == 35);
    CHECK(root.network_namespace_cookie != 0 && root.network_namespace_cookie == native.network_namespace_cookie);
    CHECK(hwt_endpoints_reversed_equal(&root, &native));
    CHECK(memcmp(root.local, &server_address, 35) == 0 && memcmp(root.peer, &client_address, 35) == 0);
    changed = native; changed.local[34] ^= 1; CHECK(!hwt_endpoints_reversed_equal(&root, &changed));
    changed = native; changed.peer_bytes = 34; CHECK(!hwt_endpoints_valid(&changed));
    int replacement = socket(AF_UNIX, SOCK_SEQPACKET | SOCK_CLOEXEC, 0); CHECK(replacement >= 0);
    CHECK(bind(replacement, (const struct sockaddr *)&server_address, size) != 0 && errno == EADDRINUSE);
    CHECK(bind(replacement, (const struct sockaddr *)&client_address, size) != 0 && errno == EADDRINUSE);
    int unnamed[2]; CHECK(socketpair(AF_UNIX, SOCK_SEQPACKET | SOCK_CLOEXEC, 0, unnamed) == 0);
    CHECK(hwt_endpoints_capture(&changed, (uintptr_t)unnamed[0]).code == HWT_ENDPOINT_REFUSED);
    int wrong_type[2]; CHECK(socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, wrong_type) == 0);
    CHECK(hwt_endpoints_capture(&changed, (uintptr_t)wrong_type[0]).code == HWT_ENDPOINT_REFUSED);
    CHECK(close(wrong_type[0]) == 0 && close(wrong_type[1]) == 0);
    CHECK(close(unnamed[0]) == 0 && close(unnamed[1]) == 0 && close(replacement) == 0);
    CHECK(close(accepted) == 0 && close(client) == 0 && close(listener) == 0);
}
