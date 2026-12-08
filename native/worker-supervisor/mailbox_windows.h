#ifndef HWT_MAILBOX_WINDOWS_H
#define HWT_MAILBOX_WINDOWS_H

#include <windows.h>
#include "supervisor_mailbox.h"

struct hwt_windows_mailbox;
struct hwt_windows_mailbox_facts {
    bool platform_supported, adoption_claimed, handles_taken, header_valid, closed, released;
    DWORD setup_error, close_error, unmap_error;
    LONG query_status;
    unsigned unknown_resources;
};

/* Disconnected local mapping receipt. Preparing resolves system APIs before
 * any capability is sent. The original launch/control and exact remote-slot
 * proof must be established separately before production adoption. */
struct hwt_windows_mailbox *hwt_windows_mailbox_prepare(void);
struct hwt_windows_mailbox_facts hwt_windows_mailbox_snapshot(const struct hwt_windows_mailbox *owner);
/* Both inputs are already-owned local handle slots supplied by the controller,
 * never decoded untrusted integers. Adopt each distinct actual handle before
 * any failure inspecting or mapping it; invalidate the caller's slots. */
DWORD hwt_windows_mailbox_take(struct hwt_windows_mailbox *owner, HANDLE *deadline, HANDLE *phase,
    const unsigned char startup[16], uint64_t frequency, int64_t startup_deadline);
/* A usable local mapping is a fact about the accessible view. The exact
 * original section identity, its initial extent, and startup authorization
 * come from the separately retained equality, launch and admission proofs. */
struct hwt_mailbox_view hwt_windows_mailbox_view(const struct hwt_windows_mailbox *owner);
/* After all users of the mappings join. Revoke borrowing, attempt each
 * release once and retain the exact unknown handles and addresses. */
DWORD hwt_windows_mailbox_close(struct hwt_windows_mailbox *owner);
DWORD hwt_windows_mailbox_destroy(struct hwt_windows_mailbox *owner);

#endif
