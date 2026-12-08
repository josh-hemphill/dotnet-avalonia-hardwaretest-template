#ifndef _WIN32
#define _GNU_SOURCE
#endif
#include "supervisor_endpoints.h"
#include <stddef.h>
#include <string.h>

#ifdef _WIN32
#define _WIN32_WINNT 0x0A00
#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
#include <ws2tcpip.h>
#pragma comment(lib, "ws2_32.lib")
typedef SOCKET native_socket;
typedef int address_length;
static uint64_t socket_error(void) { return (uint64_t)WSAGetLastError(); }
#else
#include <errno.h>
#include <limits.h>
#include <netinet/in.h>
#include <sys/socket.h>
#include <sys/un.h>
#if !defined(__linux__) || !defined(__x86_64__) || !defined(SO_NETNS_COOKIE)
#error This backend requires Linux x64 with SO_NETNS_COOKIE headers/runtime support.
#endif
typedef int native_socket;
typedef socklen_t address_length;
static uint64_t socket_error(void) { return (uint64_t)errno; }
_Static_assert(offsetof(struct sockaddr_un, sun_path) == 2, "Linux x64 abstract address ABI");
#endif

static const struct hwt_endpoint_result okay = { HWT_ENDPOINT_OK, 0 }, invalid = { HWT_ENDPOINT_INVALID, 0 },
    refused = { HWT_ENDPOINT_REFUSED, 0 };
static struct hwt_endpoint_result kernel_failure(void)
{ return (struct hwt_endpoint_result) { HWT_ENDPOINT_KERNEL_FAILURE, socket_error() }; }
static bool zero(const unsigned char *bytes, size_t length)
{
    unsigned char any = 0;
    for (size_t index = 0; index < length; ++index) any |= bytes[index];
    return any == 0;
}
static bool tcp_address(const unsigned char *bytes)
{ return bytes[0] == 127 && bytes[1] == 0 && bytes[2] == 0 && bytes[3] == 1 && (bytes[4] != 0 || bytes[5] != 0); }
static bool unix_address(const unsigned char *bytes)
{ return bytes[0] == 1 && bytes[1] == 0 && bytes[2] == 0 && !zero(bytes + 3, 32); }

bool hwt_endpoints_valid(const struct hwt_endpoint_pair *pair)
{
    if (pair == NULL || pair->local_bytes > 128 || pair->peer_bytes > 128) return false;
#ifdef _WIN32
    if (pair->network_namespace_cookie != 0 || pair->transport != HWT_ENDPOINT_TCP4) return false;
#else
    if (pair->network_namespace_cookie == 0) return false;
#endif
    bool addresses = pair->transport == HWT_ENDPOINT_TCP4
        ? pair->local_bytes == 6 && pair->peer_bytes == 6 && tcp_address(pair->local) && tcp_address(pair->peer)
        : pair->transport == HWT_ENDPOINT_UNIX_SEQPACKET && pair->local_bytes == 35 && pair->peer_bytes == 35
            && unix_address(pair->local) && unix_address(pair->peer);
    return addresses && pair->local_bytes == pair->peer_bytes
        && memcmp(pair->local, pair->peer, pair->local_bytes) != 0
        && zero(pair->local + pair->local_bytes, 128 - pair->local_bytes)
        && zero(pair->peer + pair->peer_bytes, 128 - pair->peer_bytes);
}

static bool copy_address(unsigned char output[128], uint16_t *bytes, enum hwt_endpoint_transport transport,
    const struct sockaddr_storage *address, address_length length)
{
    if (transport == HWT_ENDPOINT_TCP4) {
        if (length != (address_length)sizeof(struct sockaddr_in) || address->ss_family != AF_INET) return false;
        struct sockaddr_in ipv4;
        memcpy(&ipv4, address, sizeof(ipv4));
        memcpy(output, &ipv4.sin_addr, 4); memcpy(output + 4, &ipv4.sin_port, 2);
        *bytes = 6; return tcp_address(output);
    }
#ifndef _WIN32
    if (transport == HWT_ENDPOINT_UNIX_SEQPACKET && address->ss_family == AF_UNIX && length == 35) {
        memcpy(output, address, 35); *bytes = 35; return unix_address(output);
    }
#endif
    return false;
}

struct hwt_endpoint_result hwt_endpoints_capture(struct hwt_endpoint_pair *output, uintptr_t connected_socket)
{
    if (output == NULL) return invalid;
    memset(output, 0, sizeof(*output));
#ifdef _WIN32
    if (connected_socket == (uintptr_t)INVALID_SOCKET) return invalid;
#else
    if (connected_socket > INT_MAX) return invalid;
#endif
    native_socket socket = (native_socket)connected_socket;
    int type = 0;
    address_length option_length = (address_length)sizeof(type);
    if (getsockopt(socket, SOL_SOCKET, SO_TYPE, (char *)&type, &option_length) != 0) return kernel_failure();
    if (option_length != (address_length)sizeof(type)) return refused;
    struct sockaddr_storage local, peer;
    memset(&local, 0, sizeof(local)); memset(&peer, 0, sizeof(peer));
    address_length local_length = (address_length)sizeof(local), peer_length = (address_length)sizeof(peer);
    if (getsockname(socket, (struct sockaddr *)&local, &local_length) != 0) return kernel_failure();
    if (getpeername(socket, (struct sockaddr *)&peer, &peer_length) != 0) return kernel_failure();
    struct hwt_endpoint_pair prepared;
    memset(&prepared, 0, sizeof(prepared));
    if (local.ss_family == AF_INET && type == SOCK_STREAM) prepared.transport = HWT_ENDPOINT_TCP4;
#ifndef _WIN32
    else if (local.ss_family == AF_UNIX && type == SOCK_SEQPACKET) prepared.transport = HWT_ENDPOINT_UNIX_SEQPACKET;
#endif
    else return refused;
#ifdef _WIN32
    WSAPROTOCOL_INFOW protocol;
    memset(&protocol, 0, sizeof(protocol));
    option_length = (address_length)sizeof(protocol);
    if (getsockopt(socket, SOL_SOCKET, SO_PROTOCOL_INFOW, (char *)&protocol, &option_length) != 0)
        return kernel_failure();
    if (option_length != (address_length)sizeof(protocol) || protocol.iAddressFamily != AF_INET
        || protocol.iSocketType != SOCK_STREAM || protocol.iProtocol != IPPROTO_TCP) return refused;
#else
    int protocol = 0;
    option_length = (address_length)sizeof(protocol);
    if (getsockopt(socket, SOL_SOCKET, SO_PROTOCOL, &protocol, &option_length) != 0) return kernel_failure();
    if (option_length != (address_length)sizeof(protocol)
        || protocol != (prepared.transport == HWT_ENDPOINT_TCP4 ? IPPROTO_TCP : 0)) return refused;
#endif
#ifndef _WIN32
    option_length = sizeof(prepared.network_namespace_cookie);
    if (getsockopt(socket, SOL_SOCKET, SO_NETNS_COOKIE, &prepared.network_namespace_cookie, &option_length) != 0)
        return kernel_failure();
    if (option_length != sizeof(prepared.network_namespace_cookie) || prepared.network_namespace_cookie == 0) return refused;
#endif
    if (!copy_address(prepared.local, &prepared.local_bytes, prepared.transport, &local, local_length)
        || !copy_address(prepared.peer, &prepared.peer_bytes, prepared.transport, &peer, peer_length)
        || !hwt_endpoints_valid(&prepared)) return refused;
    *output = prepared; return okay;
}

bool hwt_endpoints_reversed_equal(const struct hwt_endpoint_pair *root, const struct hwt_endpoint_pair *native)
{
    return hwt_endpoints_valid(root) && hwt_endpoints_valid(native) && root->transport == native->transport
        && root->network_namespace_cookie == native->network_namespace_cookie
        && root->local_bytes == native->peer_bytes && root->peer_bytes == native->local_bytes
        && memcmp(root->local, native->peer, root->local_bytes) == 0
        && memcmp(root->peer, native->local, root->peer_bytes) == 0;
}
