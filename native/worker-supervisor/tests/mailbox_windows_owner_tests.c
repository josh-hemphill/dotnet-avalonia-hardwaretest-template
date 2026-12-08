#define _WIN32_WINNT 0x0A00
#define WIN32_LEAN_AND_MEAN
#include "../mailbox_windows.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <winternl.h>

#define CHECK(value) do { if (!(value)) { \
    fprintf(stderr, "%s:%d: %s (win32=%lu)\n", __FILE__, __LINE__, #value, GetLastError()); exit(1); } } while (0)

static const unsigned char startup[16] = { 61 };
static const uint64_t frequency = 10000000;
static const int64_t startup_deadline = 500;

#ifdef HWT_MAILBOX_WIN_FAULT
enum fault_mode { NO_FAULT, MISSING_QUERY, FAILED_QUERY, SHORT_QUERY, FIRST_MAP, SECOND_MAP, FAILED_RELEASE };
static enum fault_mode fault;
static unsigned map_calls, unmap_calls, close_calls;
static HANDLE held_handle;
static LPCVOID held_view;
static const LONG query_failure = (LONG)0xC0000022UL;

static NTSTATUS NTAPI test_query(HANDLE handle, OBJECT_INFORMATION_CLASS kind, PVOID information,
    ULONG capacity, PULONG returned)
{
    CHECK(handle != NULL && kind == ObjectBasicInformation && information != NULL);
    CHECK(capacity == sizeof(PUBLIC_OBJECT_BASIC_INFORMATION) && returned != NULL);
    if (fault == FAILED_QUERY) return query_failure;
    CHECK(fault == SHORT_QUERY);
    *returned = capacity - 1;
    return 0;
}

FARPROC hwt_test_mailbox_get_query(HMODULE module)
{
    if (fault == MISSING_QUERY) return NULL;
    if (fault == FAILED_QUERY || fault == SHORT_QUERY) {
        NTSTATUS (NTAPI *query)(HANDLE, OBJECT_INFORMATION_CLASS, PVOID, ULONG, PULONG) = test_query;
        FARPROC address;
        _Static_assert(sizeof(query) == sizeof(address), "Unexpected query function pointer layout");
        memcpy(&address, &query, sizeof(address));
        return address;
    }
    return GetProcAddress(module, "NtQueryObject");
}

LPVOID hwt_test_mailbox_map(HANDLE handle, DWORD access, DWORD high, DWORD low, SIZE_T bytes)
{
    ++map_calls;
    if ((fault == FIRST_MAP && map_calls == 1) || (fault == SECOND_MAP && map_calls == 2)) {
        SetLastError(ERROR_NOT_ENOUGH_MEMORY);
        return NULL;
    }
    return MapViewOfFile(handle, access, high, low, bytes);
}

BOOL hwt_test_mailbox_unmap(LPCVOID address)
{
    ++unmap_calls;
    if (fault == FAILED_RELEASE && address == held_view) {
        SetLastError(ERROR_ACCESS_DENIED);
        return FALSE;
    }
    return UnmapViewOfFile(address);
}

BOOL hwt_test_mailbox_close(HANDLE handle)
{
    ++close_calls;
    if (fault == FAILED_RELEASE && handle == held_handle) {
        SetLastError(ERROR_ACCESS_DENIED);
        return FALSE;
    }
    return CloseHandle(handle);
}
#endif

struct root_sections {
    HANDLE deadline, phase;
    struct hwt_deadline_page *deadline_view;
    struct hwt_phase_page *phase_view;
};

static struct root_sections create_sections(DWORD bytes)
{
    struct root_sections root;
    root.deadline = CreateFileMappingW(INVALID_HANDLE_VALUE, NULL, PAGE_READWRITE | SEC_COMMIT, 0, bytes, NULL);
    root.phase = CreateFileMappingW(INVALID_HANDLE_VALUE, NULL, PAGE_READWRITE | SEC_COMMIT, 0, bytes, NULL);
    CHECK(root.deadline != NULL && root.phase != NULL);
    DWORD flags;
    CHECK(GetHandleInformation(root.deadline, &flags) && flags == 0);
    CHECK(GetHandleInformation(root.phase, &flags) && flags == 0);
    root.deadline_view = MapViewOfFile(root.deadline, FILE_MAP_WRITE, 0, 0, HWT_MAILBOX_BYTES);
    root.phase_view = MapViewOfFile(root.phase, FILE_MAP_WRITE, 0, 0, HWT_MAILBOX_BYTES);
    CHECK(root.deadline_view != NULL && root.phase_view != NULL);
    CHECK(hwt_mailbox_initialize(root.deadline_view, root.phase_view, startup, frequency, startup_deadline));
    return root;
}

static void release_root(struct root_sections root)
{
    CHECK(UnmapViewOfFile(root.phase_view));
    CHECK(UnmapViewOfFile(root.deadline_view));
    CHECK(CloseHandle(root.phase));
    CHECK(CloseHandle(root.deadline));
}

static HANDLE duplicate(HANDLE source, DWORD access, BOOL inherit, DWORD options)
{
    HANDLE result = NULL;
    CHECK(DuplicateHandle(GetCurrentProcess(), source, GetCurrentProcess(), &result, access, inherit, options));
    CHECK(result != NULL);
    return result;
}

static void check_gone(HANDLE handle)
{
    DWORD flags;
    CHECK(!GetHandleInformation(handle, &flags) && GetLastError() == ERROR_INVALID_HANDLE);
}

static struct hwt_windows_mailbox *prepared(void)
{
    struct hwt_windows_mailbox *owner = hwt_windows_mailbox_prepare();
    CHECK(owner != NULL);
    CHECK(hwt_windows_mailbox_snapshot(owner).platform_supported);
    return owner;
}

static void release_owner(struct hwt_windows_mailbox *owner)
{
    CHECK(hwt_windows_mailbox_close(owner) == ERROR_SUCCESS);
    struct hwt_windows_mailbox_facts facts = hwt_windows_mailbox_snapshot(owner);
    CHECK(facts.closed && facts.released && facts.unknown_resources == 0);
    struct hwt_mailbox_view view = hwt_windows_mailbox_view(owner);
    CHECK(view.deadline == NULL && view.phase == NULL);
    CHECK(hwt_windows_mailbox_close(owner) == ERROR_SUCCESS);
    CHECK(hwt_windows_mailbox_destroy(owner) == ERROR_SUCCESS);
}

static void actual_views(void)
{
    struct root_sections root = create_sections(HWT_MAILBOX_BYTES);
    HANDLE deadline = duplicate(root.deadline, SECTION_MAP_READ, FALSE, 0);
    HANDLE phase = duplicate(root.phase, SECTION_MAP_READ | SECTION_MAP_WRITE, FALSE, 0);
    HANDLE before_deadline = deadline, before_phase = phase;
    CHECK(MapViewOfFile(deadline, FILE_MAP_WRITE, 0, 0, HWT_MAILBOX_BYTES) == NULL && GetLastError() == ERROR_ACCESS_DENIED);
    CHECK(MapViewOfFile(deadline, FILE_MAP_READ | FILE_MAP_EXECUTE, 0, 0, HWT_MAILBOX_BYTES) == NULL);
    CHECK(MapViewOfFile(phase, FILE_MAP_WRITE | FILE_MAP_EXECUTE, 0, 0, HWT_MAILBOX_BYTES) == NULL);
    struct hwt_windows_mailbox *owner = prepared();
    CHECK(hwt_windows_mailbox_take(owner, &deadline, &phase, startup, frequency, startup_deadline) == ERROR_SUCCESS);
    CHECK(deadline == NULL && phase == NULL && hwt_windows_mailbox_snapshot(owner).header_valid);
    struct hwt_mailbox_view native = hwt_windows_mailbox_view(owner);
    CHECK(native.deadline != NULL && native.phase != NULL);
    CHECK(hwt_mailbox_root_retire(root.deadline_view, 400, true));
    CHECK(hwt_mailbox_read(native).ordinary_cut && hwt_mailbox_read(native).earliest_retirement == 400);
    CHECK(hwt_mailbox_commit(native, HWT_PHASE_ACTOR_NATIVE, HWT_PHASE_NATIVE_SETUP_FAILURE).won);
    struct hwt_mailbox_view original = { root.deadline_view, root.phase_view };
    CHECK(hwt_mailbox_read(original).phase == HWT_PHASE_NATIVE_SETUP_FAILURE);
    CHECK(hwt_windows_mailbox_take(owner, &deadline, &phase, startup, frequency, startup_deadline) == ERROR_ALREADY_EXISTS);
    release_owner(owner);
    check_gone(before_deadline);
    check_gone(before_phase);
    release_root(root);
}

static void refused_access(DWORD deadline_mask, DWORD phase_mask, BOOL inherit, bool protect)
{
    struct root_sections root = create_sections(HWT_MAILBOX_BYTES);
    HANDLE deadline = duplicate(root.deadline, deadline_mask, inherit, 0);
    HANDLE phase = duplicate(root.phase, phase_mask, FALSE, 0);
    HANDLE before_deadline = deadline, before_phase = phase;
    if (protect) CHECK(SetHandleInformation(deadline, HANDLE_FLAG_PROTECT_FROM_CLOSE, HANDLE_FLAG_PROTECT_FROM_CLOSE));
    struct hwt_windows_mailbox *owner = prepared();
    CHECK(hwt_windows_mailbox_take(owner, &deadline, &phase, startup, frequency, startup_deadline) == ERROR_ACCESS_DENIED);
    CHECK(deadline == NULL && phase == NULL && !hwt_windows_mailbox_snapshot(owner).header_valid);
    /* The single test controller undoes the test-only flag before release. */
    if (protect) CHECK(SetHandleInformation(before_deadline, HANDLE_FLAG_PROTECT_FROM_CLOSE, 0));
    release_owner(owner);
    check_gone(before_deadline);
    check_gone(before_phase);
    release_root(root);
}

static void refused_handles(void)
{
    struct root_sections root = create_sections(HWT_MAILBOX_BYTES);
    HANDLE actual = duplicate(root.deadline, SECTION_MAP_READ, FALSE, 0);
    HANDLE repeated = actual, before = actual;
    struct hwt_windows_mailbox *owner = prepared();
    CHECK(hwt_windows_mailbox_take(owner, &actual, &repeated, startup, frequency, startup_deadline) == ERROR_INVALID_HANDLE);
    CHECK(actual == NULL && repeated == NULL);
    release_owner(owner);
    check_gone(before);

    actual = duplicate(root.deadline, SECTION_MAP_READ, FALSE, 0);
    before = actual;
    HANDLE pseudo = GetCurrentProcess();
    owner = prepared();
    CHECK(hwt_windows_mailbox_take(owner, &actual, &pseudo, startup, frequency, startup_deadline) == ERROR_INVALID_HANDLE);
    CHECK(actual == NULL && pseudo == NULL);
    release_owner(owner);
    check_gone(before);

    HANDLE original_event = CreateEventW(NULL, FALSE, FALSE, NULL);
    CHECK(original_event != NULL);
    HANDLE wrong = duplicate(original_event, 0, FALSE, DUPLICATE_SAME_ACCESS);
    HANDLE phase = duplicate(root.phase, SECTION_MAP_READ | SECTION_MAP_WRITE, FALSE, 0);
    HANDLE before_wrong = wrong, before_phase = phase;
    owner = prepared();
    CHECK(hwt_windows_mailbox_take(owner, &wrong, &phase, startup, frequency, startup_deadline) != ERROR_SUCCESS);
    CHECK(wrong == NULL && phase == NULL && !hwt_windows_mailbox_snapshot(owner).header_valid);
    release_owner(owner);
    check_gone(before_wrong);
    check_gone(before_phase);
    CHECK(CloseHandle(original_event));
    release_root(root);
}

typedef BOOL (WINAPI *same_object_fn)(HANDLE, HANDLE);

static void equality_proof(void)
{
    HMODULE kernel_base = GetModuleHandleW(L"KernelBase.dll");
    CHECK(kernel_base != NULL);
    FARPROC address = GetProcAddress(kernel_base, "CompareObjectHandles");
    same_object_fn same_object;
    _Static_assert(sizeof(same_object) == sizeof(address), "Unexpected comparison function pointer layout");
    memcpy(&same_object, &address, sizeof(same_object));
    CHECK(same_object != NULL);

    struct root_sections root = create_sections(HWT_MAILBOX_BYTES);
    struct root_sections lookalike = create_sections(HWT_MAILBOX_BYTES);
    struct root_sections longer = create_sections(2 * HWT_MAILBOX_BYTES);
    CHECK(memcmp(root.deadline_view, lookalike.deadline_view, HWT_MAILBOX_BYTES) == 0);
    CHECK(memcmp(root.deadline_view, longer.deadline_view, HWT_MAILBOX_BYTES) == 0);
    HANDLE attenuated = duplicate(root.deadline, SECTION_MAP_READ, FALSE, 0);
    HANDLE readback = duplicate(attenuated, 0, FALSE, DUPLICATE_SAME_ACCESS);
    CHECK(same_object(root.deadline, readback));
    CHECK(!same_object(root.phase, readback));
    CHECK(!same_object(lookalike.deadline, readback));
    CHECK(!same_object(longer.deadline, readback));
    CHECK(CloseHandle(readback));
    CHECK(CloseHandle(attenuated));
    release_root(longer);
    release_root(lookalike);
    release_root(root);
}

static void refuses_invalid_header(void)
{
    struct root_sections root = create_sections(HWT_MAILBOX_BYTES);
    HANDLE deadline = duplicate(root.deadline, SECTION_MAP_READ, FALSE, 0);
    HANDLE phase = duplicate(root.phase, SECTION_MAP_READ | SECTION_MAP_WRITE, FALSE, 0);
    HANDLE before_deadline = deadline, before_phase = phase;
    struct hwt_windows_mailbox *owner = prepared();
    unsigned char other[16] = { 62 };
    CHECK(hwt_windows_mailbox_take(owner, &deadline, &phase, other, frequency, startup_deadline) == ERROR_INVALID_DATA);
    CHECK(deadline == NULL && phase == NULL);
    struct hwt_mailbox_view view = hwt_windows_mailbox_view(owner);
    CHECK(view.deadline == NULL && view.phase == NULL);
    release_owner(owner);
    check_gone(before_deadline);
    check_gone(before_phase);
    release_root(root);
}

#ifdef HWT_MAILBOX_WIN_FAULT
static void setup_fault(enum fault_mode mode, DWORD expected, unsigned attempted_maps, unsigned successful_maps)
{
    fault = mode;
    map_calls = unmap_calls = close_calls = 0;
    struct root_sections root = create_sections(HWT_MAILBOX_BYTES);
    HANDLE deadline = duplicate(root.deadline, SECTION_MAP_READ, FALSE, 0);
    HANDLE phase = duplicate(root.phase, SECTION_MAP_READ | SECTION_MAP_WRITE, FALSE, 0);
    HANDLE before_deadline = deadline, before_phase = phase;
    struct hwt_windows_mailbox *owner = hwt_windows_mailbox_prepare();
    CHECK(owner != NULL);
    CHECK(hwt_windows_mailbox_take(owner, &deadline, &phase, startup, frequency, startup_deadline) == expected);
    CHECK(deadline == NULL && phase == NULL && map_calls == attempted_maps);
    struct hwt_windows_mailbox_facts facts = hwt_windows_mailbox_snapshot(owner);
    CHECK(facts.handles_taken && !facts.header_valid);
    if (mode == FAILED_QUERY) CHECK(facts.query_status == query_failure);
    if (mode == MISSING_QUERY) CHECK(!facts.platform_supported);
    release_owner(owner);
    CHECK(unmap_calls == successful_maps && close_calls == 2);
    check_gone(before_deadline);
    check_gone(before_phase);
    release_root(root);
    fault = NO_FAULT;
}

static void release_faults(void)
{
    map_calls = unmap_calls = close_calls = 0;
    struct root_sections root = create_sections(HWT_MAILBOX_BYTES);
    HANDLE deadline = duplicate(root.deadline, SECTION_MAP_READ, FALSE, 0);
    HANDLE phase = duplicate(root.phase, SECTION_MAP_READ | SECTION_MAP_WRITE, FALSE, 0);
    HANDLE released_handle = phase;
    held_handle = deadline;
    struct hwt_windows_mailbox *owner = prepared();
    CHECK(hwt_windows_mailbox_take(owner, &deadline, &phase, startup, frequency, startup_deadline) == ERROR_SUCCESS);
    held_view = hwt_windows_mailbox_view(owner).phase;
    fault = FAILED_RELEASE;
    CHECK(hwt_windows_mailbox_close(owner) == ERROR_ACCESS_DENIED);
    struct hwt_windows_mailbox_facts facts = hwt_windows_mailbox_snapshot(owner);
    CHECK(facts.closed && !facts.released && facts.unknown_resources == 2);
    CHECK(facts.close_error == ERROR_ACCESS_DENIED && facts.unmap_error == ERROR_ACCESS_DENIED);
    CHECK(unmap_calls == 2 && close_calls == 2);
    CHECK(hwt_windows_mailbox_close(owner) == ERROR_ACCESS_DENIED);
    CHECK(unmap_calls == 2 && close_calls == 2);
    CHECK(hwt_windows_mailbox_destroy(owner) == ERROR_BUSY);
    DWORD flags;
    CHECK(GetHandleInformation(held_handle, &flags));
    check_gone(released_handle);
    MEMORY_BASIC_INFORMATION view;
    CHECK(VirtualQuery(held_view, &view, sizeof(view)) == sizeof(view) && view.Type == MEM_MAPPED);
    release_root(root);
    /* The test-only executable exits with the explicitly unresolved pair. */
}
#endif

int main(void)
{
    actual_views(); puts("PASS win-map-owner-01");
    refused_access(SECTION_MAP_READ | SECTION_MAP_WRITE, SECTION_MAP_READ | SECTION_MAP_WRITE, FALSE, false); puts("PASS win-map-owner-02");
    refused_access(SECTION_MAP_READ, SECTION_MAP_WRITE, FALSE, false); puts("PASS win-map-owner-03");
    refused_access(SECTION_MAP_READ, SECTION_MAP_READ | SECTION_MAP_WRITE | SECTION_QUERY, FALSE, false); puts("PASS win-map-owner-04");
    refused_access(SECTION_MAP_READ | SECTION_MAP_EXECUTE, SECTION_MAP_READ | SECTION_MAP_WRITE, FALSE, false); puts("PASS win-map-owner-05");
    refused_access(SECTION_MAP_READ, SECTION_MAP_READ | SECTION_MAP_WRITE, TRUE, false); puts("PASS win-map-owner-06");
    refused_access(SECTION_MAP_READ, SECTION_MAP_READ | SECTION_MAP_WRITE, FALSE, true); puts("PASS win-map-owner-07");
    refused_handles(); puts("PASS win-map-owner-08");
    equality_proof(); puts("PASS win-map-owner-09");
    refuses_invalid_header(); puts("PASS win-map-owner-10");
#ifdef HWT_MAILBOX_WIN_FAULT
    setup_fault(MISSING_QUERY, ERROR_NOT_SUPPORTED, 0, 0); puts("PASS win-map-owner-fault-01");
    setup_fault(FAILED_QUERY, ERROR_INVALID_DATA, 0, 0); puts("PASS win-map-owner-fault-02");
    setup_fault(SHORT_QUERY, ERROR_INVALID_DATA, 0, 0); puts("PASS win-map-owner-fault-03");
    setup_fault(FIRST_MAP, ERROR_NOT_ENOUGH_MEMORY, 1, 0); puts("PASS win-map-owner-fault-04");
    setup_fault(SECOND_MAP, ERROR_NOT_ENOUGH_MEMORY, 2, 1); puts("PASS win-map-owner-fault-05");
    release_faults(); puts("PASS win-map-owner-fault-06");
#endif
    return 0;
}
