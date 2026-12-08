#include "../supervisor_auth.h"
#include <stdio.h>
#include <stdlib.h>

void hwt_auth_platform_test(void)
{
    /* Actual CNG RNG and both HMAC/SHA pseudo-handles are exercised by common
     * golden/proof tests. No fault-injected Windows RNG denial is claimed. */
    unsigned char output[32];
    if (hwt_auth_random(output).code != HWT_AUTH_OK) {
        fputs("CNG RNG failed.\n", stderr); exit(1);
    }
}
