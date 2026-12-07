#define _WIN32_WINNT 0x0A00
#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
#include "../supervisor_endpoints.h"
#include <stdio.h>
#include <stdlib.h>

void hwt_endpoints_platform_tests(void)
{
    /* Unsupported AF_UNIX input cannot become an acknowledged TCP role by
     * copying a well-shaped wire object. Native capture itself is TCP-only. */
    struct hwt_endpoint_pair fabricated;
    ZeroMemory(&fabricated, sizeof(fabricated));
    fabricated.transport = HWT_ENDPOINT_UNIX_SEQPACKET;
    fabricated.local_bytes = fabricated.peer_bytes = 35;
    fabricated.local[0] = fabricated.peer[0] = 1;
    fabricated.local[3] = fabricated.peer[3] = 1;
    if (hwt_endpoints_valid(&fabricated)) { fputs("Unsupported Unix facts accepted on Windows.\n", stderr); exit(1); }
}
