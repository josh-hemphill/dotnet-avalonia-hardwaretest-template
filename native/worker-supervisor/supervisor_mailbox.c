#include "supervisor_mailbox.h"
#include <string.h>

#if defined(_WIN32) && defined(_M_X64)
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
static uint64_t load64(const uint64_t *slot)
{
    /* A genuine read: Interlocked RMW would fault on the read-only deadline
     * mapping. Aligned x64 load + full compiler/CPU fence is acquire. */
    uint64_t value = *(const volatile uint64_t *)slot;
    MemoryBarrier();
    return value;
}
static void store64(uint64_t *slot, uint64_t value)
{ (void)InterlockedExchange64((volatile LONG64 *)slot, (LONG64)value); }
static uint64_t compare64(uint64_t *slot, uint64_t expected, uint64_t desired)
{ return (uint64_t)InterlockedCompareExchange64((volatile LONG64 *)slot, (LONG64)desired, (LONG64)expected); }
#elif defined(__linux__) && defined(__x86_64__)
#if __GCC_ATOMIC_LONG_LOCK_FREE != 2 || __GCC_ATOMIC_LLONG_LOCK_FREE != 2
#error Shared x64 atomics must never use a process-local lock.
#endif
static uint64_t load64(const uint64_t *slot) { return __atomic_load_n(slot, __ATOMIC_ACQUIRE); }
static void store64(uint64_t *slot, uint64_t value) { __atomic_store_n(slot, value, __ATOMIC_RELEASE); }
static uint64_t compare64(uint64_t *slot, uint64_t expected, uint64_t desired)
{
    (void)__atomic_compare_exchange_n(slot, &expected, desired, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE);
    return expected;
}
#else
#error Shared mailbox ABI is qualified only for Windows x64 and Linux x64.
#endif

_Static_assert(sizeof(struct hwt_mailbox_header) == 40, "Header ABI");
_Static_assert(sizeof(struct hwt_deadline_page) == HWT_MAILBOX_BYTES, "Deadline extent ABI");
_Static_assert(sizeof(struct hwt_phase_page) == HWT_MAILBOX_BYTES, "Phase extent ABI");
_Static_assert(offsetof(struct hwt_deadline_page, startup_deadline) == 40, "Startup deadline ABI");
_Static_assert(offsetof(struct hwt_deadline_page, earliest_retirement) == 64, "Retirement atomic ABI");
_Static_assert(offsetof(struct hwt_deadline_page, ordinary_cut) == 72, "Cut atomic ABI");
_Static_assert(offsetof(struct hwt_phase_page, phase) == 64, "Phase atomic ABI");

static const unsigned char deadline_magic[8] = { 'H', 'W', 'T', 'D', 'E', '0', '1', 0 };
static const unsigned char phase_magic[8] = { 'H', 'W', 'T', 'P', 'H', '0', '1', 0 };

static bool aligned(const void *pointer)
{ return pointer != NULL && (uintptr_t)pointer % 64 == 0; }
static bool separate_pages(const void *left, const void *right)
{
    if (!aligned(left) || !aligned(right)) return false;
    uintptr_t first = (uintptr_t)left, second = (uintptr_t)right;
    return first < second ? second - first >= HWT_MAILBOX_BYTES : first - second >= HWT_MAILBOX_BYTES;
}
static bool nonzero_id(const unsigned char id[16])
{
    if (id == NULL) return false;
    unsigned char any = 0;
    for (unsigned index = 0; index < 16; ++index) any |= id[index];
    return any != 0;
}
static enum hwt_startup_phase phase_value(uint64_t value)
{ return value <= HWT_PHASE_ROOT_OWNERSHIP_UNKNOWN ? (enum hwt_startup_phase)value : HWT_PHASE_INVALID; }

bool hwt_mailbox_initialize(struct hwt_deadline_page *deadline, struct hwt_phase_page *phase,
    const unsigned char startup_id[16], uint64_t frequency, int64_t startup_deadline)
{
    if (!separate_pages(deadline, phase)
        || !nonzero_id(startup_id) || frequency == 0 || frequency > INT64_MAX || startup_deadline <= 0) return false;
    unsigned char retained_id[16];
    memcpy(retained_id, startup_id, sizeof(retained_id));
    memset(deadline, 0, sizeof(*deadline));
    memset(phase, 0, sizeof(*phase));
    memcpy(deadline->header.magic, deadline_magic, 8);
    deadline->header.version = HWT_MAILBOX_VERSION; deadline->header.bytes = HWT_MAILBOX_BYTES;
    memcpy(deadline->header.startup_id, retained_id, 16);
    deadline->header.clock_frequency = frequency;
    deadline->startup_deadline = startup_deadline;
    deadline->earliest_retirement = HWT_NO_RETIREMENT;
    phase->header = deadline->header;
    memcpy(phase->header.magic, phase_magic, 8);
    return true;
}

static bool header_valid(const struct hwt_mailbox_header *header, const unsigned char magic[8],
    const unsigned char id[16], uint64_t frequency)
{
    return memcmp(header->magic, magic, 8) == 0 && header->version == HWT_MAILBOX_VERSION
        && header->bytes == HWT_MAILBOX_BYTES && memcmp(header->startup_id, id, 16) == 0
        && header->clock_frequency == frequency;
}
static bool all_zero(const unsigned char *bytes, size_t count)
{
    unsigned char any = 0;
    for (size_t index = 0; index < count; ++index) any |= bytes[index];
    return any == 0;
}
bool hwt_mailbox_validate(struct hwt_mailbox_view view, const unsigned char id[16],
    uint64_t frequency, int64_t startup_deadline)
{
    if (!separate_pages(view.deadline, view.phase)
        || !nonzero_id(id) || frequency == 0 || frequency > INT64_MAX || startup_deadline <= 0) return false;
    if (!header_valid(&view.deadline->header, deadline_magic, id, frequency)
        || !header_valid(&view.phase->header, phase_magic, id, frequency)
        || view.deadline->startup_deadline != startup_deadline
        || !all_zero(view.deadline->reserved0, sizeof(view.deadline->reserved0))
        || !all_zero(view.deadline->reserved1, sizeof(view.deadline->reserved1))
        || !all_zero(view.phase->reserved0, sizeof(view.phase->reserved0))
        || !all_zero(view.phase->reserved1, sizeof(view.phase->reserved1))) return false;
    return hwt_mailbox_read(view).valid;
}

struct hwt_mailbox_snapshot hwt_mailbox_read(struct hwt_mailbox_view view)
{
    struct hwt_mailbox_snapshot result = { HWT_PHASE_INVALID, 0, true, false };
    if (!aligned(view.deadline) || !aligned(view.phase)) return result;
    /* A visible cut acquires the earlier finite-deadline publication. Reading
     * the deadline first could pair its old sentinel with a newly visible cut. */
    uint64_t cut = load64(&view.deadline->ordinary_cut);
    result.earliest_retirement = (int64_t)load64((const uint64_t *)&view.deadline->earliest_retirement);
    result.phase = phase_value(load64(&view.phase->phase));
    result.ordinary_cut = cut != 0;
    result.valid = result.phase != HWT_PHASE_INVALID && result.earliest_retirement > 0 && cut <= 1
        && (!result.ordinary_cut || result.earliest_retirement != HWT_NO_RETIREMENT);
    return result;
}

static struct hwt_phase_commit commit_phase(struct hwt_mailbox_view view, enum hwt_startup_phase proposed)
{
    uint64_t previous = compare64(&view.phase->phase, HWT_PHASE_PENDING, (uint64_t)proposed);
    struct hwt_phase_commit result = { previous == HWT_PHASE_PENDING ? proposed : phase_value(previous),
        previous == HWT_PHASE_PENDING };
    return result;
}

struct hwt_phase_commit hwt_mailbox_commit(struct hwt_mailbox_view view,
    enum hwt_phase_actor actor, enum hwt_startup_phase proposed)
{
    bool root_cause = proposed == HWT_PHASE_READY || proposed == HWT_PHASE_ROOT_TIMEOUT
        || proposed == HWT_PHASE_ROOT_CANCELLED || proposed == HWT_PHASE_ROOT_ORDINARY_CUT
        || proposed == HWT_PHASE_ROOT_OWNERSHIP_UNKNOWN;
    bool native_cause = proposed == HWT_PHASE_NATIVE_EXACT_EXIT
        || proposed == HWT_PHASE_NATIVE_SETUP_FAILURE || proposed == HWT_PHASE_NATIVE_TRANSPORT_LOSS
        || proposed == HWT_PHASE_NATIVE_CONTROL_LOSS;
    if (!aligned(view.phase) || !((actor == HWT_PHASE_ACTOR_ROOT && root_cause)
        || (actor == HWT_PHASE_ACTOR_NATIVE && native_cause)))
        return (struct hwt_phase_commit) { HWT_PHASE_INVALID, false };
    if (proposed == HWT_PHASE_READY) {
        struct hwt_mailbox_snapshot state = hwt_mailbox_read(view);
        if (!state.valid)
            return (struct hwt_phase_commit) { HWT_PHASE_INVALID, false };
        /* A legitimate later cut cannot erase the original terminal cause.
         * Returning that history is never another successful commitment. */
        if (state.phase != HWT_PHASE_PENDING)
            return (struct hwt_phase_commit) { state.phase, false };
        if (state.ordinary_cut || state.earliest_retirement != HWT_NO_RETIREMENT)
            return (struct hwt_phase_commit) { HWT_PHASE_INVALID, false };
    }
    return commit_phase(view, proposed);
}

bool hwt_mailbox_root_retire(struct hwt_deadline_page *deadline, int64_t earlier, bool cut)
{
    if (!aligned(deadline) || earlier <= 0 || earlier == HWT_NO_RETIREMENT) return false;
    uint64_t current = load64((const uint64_t *)&deadline->earliest_retirement);
    if (current == 0 || current > INT64_MAX || load64(&deadline->ordinary_cut) > 1) return false;
    if ((uint64_t)earlier < current) store64((uint64_t *)&deadline->earliest_retirement, (uint64_t)earlier);
    if (cut) store64(&deadline->ordinary_cut, 1);
    return true;
}

struct hwt_phase_commit hwt_mailbox_expire(struct hwt_mailbox_view view, int64_t fresh_now)
{
    if (!aligned(view.deadline) || !aligned(view.phase) || fresh_now < 0
        || view.deadline->startup_deadline <= 0) return (struct hwt_phase_commit) { HWT_PHASE_INVALID, false };
    if (fresh_now < view.deadline->startup_deadline)
        return (struct hwt_phase_commit) { phase_value(load64(&view.phase->phase)), false };
    return commit_phase(view, HWT_PHASE_NATIVE_STARTUP_EXPIRED);
}
