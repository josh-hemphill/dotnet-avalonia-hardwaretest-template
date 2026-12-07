#define _GNU_SOURCE
#include "../supervisor_auth.h"
#include <errno.h>
#include <linux/audit.h>
#include <linux/filter.h>
#include <linux/seccomp.h>
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/prctl.h>
#include <sys/syscall.h>
#include <unistd.h>

#define CHECK(value) do { if (!(value)) { \
    fprintf(stderr, "%s:%d: %s (errno=%d)\n", __FILE__, __LINE__, #value, errno); exit(1); } } while (0)

void hwt_auth_platform_test(void)
{
    /* Last test in this isolated native fixture. No other process's syscall
     * policy changes, and the bounded 32-attempt failure has no entropy fallback. */
    struct sock_filter instructions[] = {
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, arch)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, AUDIT_ARCH_X86_64, 1, 0),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_KILL_PROCESS),
        BPF_STMT(BPF_LD | BPF_W | BPF_ABS, offsetof(struct seccomp_data, nr)),
        BPF_JUMP(BPF_JMP | BPF_JEQ | BPF_K, SYS_getrandom, 0, 1),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ERRNO | EINTR),
        BPF_STMT(BPF_RET | BPF_K, SECCOMP_RET_ALLOW)
    };
    struct sock_fprog program = { (unsigned short)(sizeof(instructions) / sizeof(instructions[0])), instructions };
    CHECK(prctl(PR_SET_NO_NEW_PRIVS, 1UL, 0UL, 0UL, 0UL) == 0);
    CHECK(prctl(PR_SET_SECCOMP, (unsigned long)SECCOMP_MODE_FILTER,
        (unsigned long)(uintptr_t)&program, 0UL, 0UL) == 0);
    unsigned char output[32]; memset(output, 0xCC, sizeof(output));
    struct hwt_auth_result result = hwt_auth_random(output);
    CHECK(result.code == HWT_AUTH_CRYPTO_FAILURE && result.native_error == EINTR);
    for (unsigned index = 0; index < sizeof(output); ++index) CHECK(output[index] == 0);
}
