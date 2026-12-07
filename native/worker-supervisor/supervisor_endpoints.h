#ifndef HWT_SUPERVISOR_ENDPOINTS_H
#define HWT_SUPERVISOR_ENDPOINTS_H

#include <stdbool.h>
#include <stdint.h>

/* Private bootstrap facts, not target identity or authority. Caller pins the
 * exact connected socket and original exclusive bind leases before capture,
 * through ACK/transfer and all IO users. No descriptor reopen/current-socket
 * lookup; no OS query under Root's admission gate. */
enum hwt_endpoint_transport { HWT_ENDPOINT_TCP4 = 1, HWT_ENDPOINT_UNIX_SEQPACKET = 2 };
enum hwt_endpoint_code { HWT_ENDPOINT_OK, HWT_ENDPOINT_INVALID, HWT_ENDPOINT_REFUSED, HWT_ENDPOINT_KERNEL_FAILURE };
struct hwt_endpoint_result { enum hwt_endpoint_code code; uint64_t native_error; };
struct hwt_endpoint_pair {
    enum hwt_endpoint_transport transport;
    uint64_t network_namespace_cookie; /* Linux actual SO_NETNS_COOKIE; Windows N/A zero. */
    uint16_t local_bytes, peer_bytes;
    unsigned char local[128], peer[128];
};
/* TCP canonical bytes: network IPv4[4]+port[2], loopback/nonzero only. Unix:
 * exact Linux family[2]+abstract name[33] (zero+fresh32bytes). Neither hostname
 * nor printable/pathname conversion. This struct is NOT a wire format. Its
 * originating socket type, namespace and all leases need actual proof. */
struct hwt_endpoint_result hwt_endpoints_capture(struct hwt_endpoint_pair *output, uintptr_t connected_socket);
bool hwt_endpoints_valid(const struct hwt_endpoint_pair *pair);
bool hwt_endpoints_reversed_equal(const struct hwt_endpoint_pair *root, const struct hwt_endpoint_pair *native);

#endif
