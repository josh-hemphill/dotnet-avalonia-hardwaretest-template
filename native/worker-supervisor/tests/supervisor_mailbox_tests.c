#include "../supervisor_mailbox.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#else
#include <pthread.h>
#endif

#define CHECK(value) do { if (!(value)) { \
    fprintf(stderr, "%s:%d: %s\n", __FILE__, __LINE__, #value); exit(1); } } while (0)

static const unsigned char identity[16] = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 };
struct fixture { struct hwt_deadline_page deadline; struct hwt_phase_page phase; };
static struct hwt_mailbox_view reset(struct fixture *fixture)
{
    CHECK(hwt_mailbox_initialize(&fixture->deadline, &fixture->phase, identity, 1000000000, 500));
    struct hwt_mailbox_view view = { &fixture->deadline, &fixture->phase };
    CHECK(hwt_mailbox_validate(view, identity, 1000000000, 500)); return view;
}

static void golden_layout_and_initial_state(void)
{
    struct fixture fixture; struct hwt_mailbox_view view = reset(&fixture);
    const unsigned char *bytes = (const unsigned char *)&fixture.deadline;
    CHECK(memcmp(bytes, "HWTDE01\0", 8) == 0 && bytes[8] == 1 && bytes[9] == 0);
    CHECK(bytes[12] == 0 && bytes[13] == 16 && bytes[14] == 0 && bytes[15] == 0);
    CHECK(memcmp(bytes + 16, identity, 16) == 0);
    CHECK(bytes[32] == 0 && bytes[33] == 202 && bytes[34] == 154 && bytes[35] == 59);
    CHECK(bytes[40] == 244 && bytes[41] == 1 && bytes[42] == 0);
    CHECK(bytes[64] == 255 && bytes[71] == 127 && bytes[72] == 0);
    CHECK(memcmp(fixture.phase.header.magic, "HWTPH01\0", 8) == 0);
    struct hwt_mailbox_snapshot state = hwt_mailbox_read(view);
    CHECK(state.valid && state.phase == HWT_PHASE_PENDING && !state.ordinary_cut
        && state.earliest_retirement == HWT_NO_RETIREMENT);
    CHECK(hwt_mailbox_initialize(&fixture.deadline, &fixture.phase, fixture.deadline.header.startup_id, 1000000000, 500));
    CHECK(hwt_mailbox_validate(view, identity, 1000000000, 500));
}

static void validation_rejects_wrong_identity_and_corruption(void)
{
    struct fixture fixture; struct hwt_mailbox_view view = reset(&fixture);
    unsigned char other[16] = { 2 };
    CHECK(!hwt_mailbox_validate(view, other, 1000000000, 500));
    CHECK(!hwt_mailbox_validate(view, identity, 1000, 500));
    CHECK(!hwt_mailbox_validate(view, identity, 1000000000, 501));
    fixture.phase.header.version = 2; CHECK(!hwt_mailbox_validate(view, identity, 1000000000, 500));
    view = reset(&fixture); fixture.deadline.reserved1[400] = 1;
    CHECK(!hwt_mailbox_validate(view, identity, 1000000000, 500));
    view = reset(&fixture); fixture.phase.phase = 11; CHECK(!hwt_mailbox_read(view).valid);
    CHECK(hwt_mailbox_commit(view, HWT_PHASE_ACTOR_ROOT, HWT_PHASE_READY).phase == HWT_PHASE_INVALID);
    view = reset(&fixture); fixture.deadline.ordinary_cut = 2; CHECK(!hwt_mailbox_read(view).valid);
    CHECK(!hwt_mailbox_commit(view, HWT_PHASE_ACTOR_ROOT, HWT_PHASE_READY).won);
    CHECK(fixture.phase.phase == HWT_PHASE_PENDING);
    CHECK(!hwt_mailbox_root_retire(&fixture.deadline, 600, false));
    view = reset(&fixture); fixture.deadline.earliest_retirement = -1; CHECK(!hwt_mailbox_read(view).valid);
    CHECK(hwt_mailbox_commit(view, HWT_PHASE_ACTOR_ROOT, HWT_PHASE_READY).phase == HWT_PHASE_INVALID);
    CHECK(fixture.phase.phase == HWT_PHASE_PENDING);
    view = reset(&fixture); fixture.deadline.ordinary_cut = 1;
    CHECK(!hwt_mailbox_read(view).valid);
    CHECK(!hwt_mailbox_initialize(NULL, &fixture.phase, identity, 1, 1));
    unsigned char empty[16] = { 0 };
    CHECK(!hwt_mailbox_initialize(&fixture.deadline, &fixture.phase, empty, 1, 1));
    CHECK(!hwt_mailbox_initialize(&fixture.deadline, &fixture.phase, identity, 0, 1));
    CHECK(!hwt_mailbox_initialize(&fixture.deadline, &fixture.phase, identity, 1, 0));
    CHECK(!hwt_mailbox_initialize(&fixture.deadline, (struct hwt_phase_page *)((unsigned char *)&fixture.deadline + 64), identity, 1, 1));
}

static void actor_permissions_and_one_way_causes(void)
{
    struct fixture fixture; struct hwt_mailbox_view view = reset(&fixture);
    CHECK(hwt_mailbox_commit(view, HWT_PHASE_ACTOR_NATIVE, HWT_PHASE_READY).phase == HWT_PHASE_INVALID);
    CHECK(hwt_mailbox_commit(view, HWT_PHASE_ACTOR_ROOT, HWT_PHASE_NATIVE_EXACT_EXIT).phase == HWT_PHASE_INVALID);
    CHECK(hwt_mailbox_commit(view, HWT_PHASE_ACTOR_ROOT, HWT_PHASE_PENDING).phase == HWT_PHASE_INVALID);
    CHECK(hwt_mailbox_commit(view, HWT_PHASE_ACTOR_NATIVE, HWT_PHASE_NATIVE_STARTUP_EXPIRED).phase == HWT_PHASE_INVALID);
    CHECK(hwt_mailbox_read(view).phase == HWT_PHASE_PENDING);
    for (int proposed = HWT_PHASE_READY; proposed <= HWT_PHASE_ROOT_OWNERSHIP_UNKNOWN; ++proposed) {
        view = reset(&fixture);
        enum hwt_startup_phase phase = (enum hwt_startup_phase)proposed;
        enum hwt_phase_actor actor = phase == HWT_PHASE_READY || phase == HWT_PHASE_ROOT_TIMEOUT
            || phase == HWT_PHASE_ROOT_CANCELLED || phase == HWT_PHASE_ROOT_ORDINARY_CUT
            || phase == HWT_PHASE_ROOT_OWNERSHIP_UNKNOWN ? HWT_PHASE_ACTOR_ROOT : HWT_PHASE_ACTOR_NATIVE;
        if (phase == HWT_PHASE_NATIVE_STARTUP_EXPIRED) {
            CHECK(hwt_mailbox_commit(view, actor, phase).phase == HWT_PHASE_INVALID);
            CHECK(hwt_mailbox_expire(view, 500).won);
        } else CHECK(hwt_mailbox_commit(view, actor, phase).won);
        CHECK(hwt_mailbox_commit(view, HWT_PHASE_ACTOR_ROOT, HWT_PHASE_READY).phase == phase);
        CHECK(!hwt_mailbox_commit(view, HWT_PHASE_ACTOR_ROOT, HWT_PHASE_READY).won);
        CHECK(hwt_mailbox_commit(view, HWT_PHASE_ACTOR_NATIVE, HWT_PHASE_NATIVE_EXACT_EXIT).phase == phase);
        CHECK(!hwt_mailbox_commit(view, HWT_PHASE_ACTOR_NATIVE, HWT_PHASE_NATIVE_EXACT_EXIT).won);
        CHECK(hwt_mailbox_read(view).phase == phase);
    }
}

static void both_startup_expiry_orders(void)
{
    struct fixture fixture; struct hwt_mailbox_view view = reset(&fixture);
    CHECK(hwt_mailbox_expire(view, 499).phase == HWT_PHASE_PENDING);
    CHECK(!hwt_mailbox_expire(view, 499).won);
    CHECK(hwt_mailbox_expire(view, 500).won);
    CHECK(hwt_mailbox_expire(view, 500).phase == HWT_PHASE_NATIVE_STARTUP_EXPIRED);
    CHECK(!hwt_mailbox_expire(view, 500).won);
    CHECK(hwt_mailbox_commit(view, HWT_PHASE_ACTOR_ROOT, HWT_PHASE_READY).phase == HWT_PHASE_NATIVE_STARTUP_EXPIRED);
    view = reset(&fixture);
    CHECK(hwt_mailbox_commit(view, HWT_PHASE_ACTOR_ROOT, HWT_PHASE_READY).phase == HWT_PHASE_READY);
    CHECK(hwt_mailbox_expire(view, 1000).phase == HWT_PHASE_READY);
    CHECK(!hwt_mailbox_expire(view, 1000).won);
    CHECK(hwt_mailbox_root_retire(&fixture.deadline, 700, true));
    struct hwt_mailbox_snapshot state = hwt_mailbox_read(view);
    CHECK(state.valid && state.phase == HWT_PHASE_READY && state.ordinary_cut && state.earliest_retirement == 700);
    struct hwt_phase_commit replay = hwt_mailbox_commit(view, HWT_PHASE_ACTOR_ROOT, HWT_PHASE_READY);
    CHECK(replay.phase == HWT_PHASE_READY && !replay.won);
    CHECK(hwt_mailbox_root_retire(&fixture.deadline, 900, false));
    CHECK(hwt_mailbox_read(view).earliest_retirement == 700 && hwt_mailbox_read(view).ordinary_cut);
    CHECK(hwt_mailbox_root_retire(&fixture.deadline, 600, false));
    CHECK(hwt_mailbox_read(view).earliest_retirement == 600 && hwt_mailbox_read(view).ordinary_cut);
    CHECK(!hwt_mailbox_root_retire(&fixture.deadline, 0, true));
    CHECK(hwt_mailbox_expire(view, -1).phase == HWT_PHASE_INVALID);
    view = reset(&fixture);
    CHECK(!hwt_mailbox_root_retire(&fixture.deadline, HWT_NO_RETIREMENT, true));
    CHECK(!hwt_mailbox_read(view).ordinary_cut && hwt_mailbox_read(view).earliest_retirement == HWT_NO_RETIREMENT);
    CHECK(hwt_mailbox_root_retire(&fixture.deadline, HWT_NO_RETIREMENT - 1, false));
    CHECK(hwt_mailbox_read(view).earliest_retirement == HWT_NO_RETIREMENT - 1);
    CHECK(hwt_mailbox_commit(view, HWT_PHASE_ACTOR_ROOT, HWT_PHASE_READY).phase == HWT_PHASE_INVALID);
    view = reset(&fixture);
    CHECK(hwt_mailbox_commit(view, HWT_PHASE_ACTOR_NATIVE, HWT_PHASE_NATIVE_EXACT_EXIT).won);
    CHECK(hwt_mailbox_root_retire(&fixture.deadline, 700, true));
    replay = hwt_mailbox_commit(view, HWT_PHASE_ACTOR_ROOT, HWT_PHASE_READY);
    CHECK(replay.phase == HWT_PHASE_NATIVE_EXACT_EXIT && !replay.won);
}

struct contender { struct hwt_mailbox_view view; enum hwt_phase_actor actor; enum hwt_startup_phase cause, winner; bool won; };
#ifdef _WIN32
static DWORD WINAPI contend(LPVOID argument)
#else
static void *contend(void *argument)
#endif
{
    struct contender *contender = argument;
    struct hwt_phase_commit result = hwt_mailbox_commit(contender->view, contender->actor, contender->cause);
    contender->winner = result.phase; contender->won = result.won;
    return 0;
}

static void concurrent_cause_is_atomically_complete(void)
{
    struct fixture fixture;
    for (unsigned iteration = 0; iteration < 1000; ++iteration) {
        struct hwt_mailbox_view view = reset(&fixture);
        struct contender root = { view, HWT_PHASE_ACTOR_ROOT, HWT_PHASE_READY, HWT_PHASE_INVALID, false };
        struct contender native = { view, HWT_PHASE_ACTOR_NATIVE, HWT_PHASE_NATIVE_EXACT_EXIT, HWT_PHASE_INVALID, false };
#ifdef _WIN32
        HANDLE first = CreateThread(NULL, 0, contend, &root, 0, NULL); CHECK(first != NULL);
        HANDLE second = CreateThread(NULL, 0, contend, &native, 0, NULL); CHECK(second != NULL);
        CHECK(WaitForSingleObject(first, 5000) == WAIT_OBJECT_0);
        CHECK(WaitForSingleObject(second, 5000) == WAIT_OBJECT_0);
        CHECK(CloseHandle(first)); CHECK(CloseHandle(second));
#else
        pthread_t first, second;
        CHECK(pthread_create(&first, NULL, contend, &root) == 0);
        CHECK(pthread_create(&second, NULL, contend, &native) == 0);
        CHECK(pthread_join(first, NULL) == 0); CHECK(pthread_join(second, NULL) == 0);
#endif
        CHECK(root.winner == native.winner);
        CHECK(root.won != native.won);
        CHECK(root.winner == HWT_PHASE_READY || root.winner == HWT_PHASE_NATIVE_EXACT_EXIT);
        CHECK(hwt_mailbox_read(view).phase == root.winner);
    }
}

extern void hwt_mailbox_platform_tests(void);
int main(void)
{
    golden_layout_and_initial_state(); puts("PASS mailbox-01");
    validation_rejects_wrong_identity_and_corruption(); puts("PASS mailbox-02");
    actor_permissions_and_one_way_causes(); puts("PASS mailbox-03");
    both_startup_expiry_orders(); puts("PASS mailbox-04");
    concurrent_cause_is_atomically_complete(); puts("PASS mailbox-05");
    hwt_mailbox_platform_tests(); puts("PASS mailbox-06");
    return 0;
}
