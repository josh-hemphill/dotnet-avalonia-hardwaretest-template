#define _WIN32_WINNT 0x0A00
#define WIN32_LEAN_AND_MEAN
#include "mailbox_windows.h"
#include <winternl.h>
#include <stdlib.h>
#include <string.h>

#if !defined(_WIN32) || !defined(_M_X64)
#error This mapping owner requires Windows x64.
#endif

_Static_assert(SECTION_MAP_READ == 0x4 && SECTION_MAP_WRITE == 0x2, "Unexpected section access masks");
typedef NTSTATUS (NTAPI *query_object_fn)(HANDLE, OBJECT_INFORMATION_CLASS, PVOID, ULONG, PULONG);
_Static_assert(sizeof(query_object_fn) == sizeof(FARPROC), "Unexpected query function pointer layout");

#ifdef HWT_MAILBOX_WIN_FAULT
/* Fault fixture only. The ordinary executable links the platform calls. */
extern FARPROC hwt_test_mailbox_get_query(HMODULE);
extern LPVOID hwt_test_mailbox_map(HANDLE, DWORD, DWORD, DWORD, SIZE_T);
extern BOOL hwt_test_mailbox_unmap(LPCVOID);
extern BOOL hwt_test_mailbox_close(HANDLE);
#define mailbox_get_query(module) hwt_test_mailbox_get_query(module)
#define mailbox_map hwt_test_mailbox_map
#define mailbox_unmap hwt_test_mailbox_unmap
#define mailbox_close hwt_test_mailbox_close
#else
#define mailbox_get_query(module) GetProcAddress((module), "NtQueryObject")
#define mailbox_map MapViewOfFile
#define mailbox_unmap UnmapViewOfFile
#define mailbox_close CloseHandle
#endif

struct hwt_windows_mailbox {
    HANDLE deadline_handle, phase_handle;
    void *deadline_view, *phase_view;
    query_object_fn query;
    struct hwt_windows_mailbox_facts facts;
    struct { bool mapping; uintptr_t resource; DWORD error; } unknown[4];
};

struct hwt_windows_mailbox *hwt_windows_mailbox_prepare(void)
{
    struct hwt_windows_mailbox *owner = calloc(1, sizeof(*owner));
    if (owner == NULL) return NULL;

    SYSTEM_INFO system;
    GetSystemInfo(&system);
    HMODULE system_ntdll = GetModuleHandleW(L"ntdll.dll");
    if (system_ntdll != NULL) {
        FARPROC address = mailbox_get_query(system_ntdll);
        memcpy(&owner->query, &address, sizeof(owner->query));
    }
    owner->facts.platform_supported = system.dwPageSize == HWT_MAILBOX_BYTES && owner->query != NULL;
    return owner;
}

struct hwt_windows_mailbox_facts hwt_windows_mailbox_snapshot(const struct hwt_windows_mailbox *owner)
{
    return owner->facts;
}

static bool ordinary_handle(HANDLE handle)
{
    /* Reject reserved pseudo-handle encodings. Positive values still require
     * ownership provenance from the actual controller; this is no validator
     * for arbitrary input obtained from the control stream. */
    return handle != NULL && (uintptr_t)handle <= (uintptr_t)INT64_MAX;
}

static DWORD check_access(struct hwt_windows_mailbox *owner, HANDLE handle, ACCESS_MASK expected)
{
    DWORD flags;
    if (!GetHandleInformation(handle, &flags)) return GetLastError();
    if ((flags & (HANDLE_FLAG_INHERIT | HANDLE_FLAG_PROTECT_FROM_CLOSE)) != 0) return ERROR_ACCESS_DENIED;

    PUBLIC_OBJECT_BASIC_INFORMATION basic = { 0 };
    ULONG actual_length = 0;
    owner->facts.query_status = owner->query(handle, ObjectBasicInformation, &basic, (ULONG)sizeof(basic), &actual_length);
    if (owner->facts.query_status != 0 || actual_length != sizeof(basic)) return ERROR_INVALID_DATA;
    return basic.GrantedAccess == expected ? ERROR_SUCCESS : ERROR_ACCESS_DENIED;
}

static DWORD check_view(void *view, DWORD protection)
{
    MEMORY_BASIC_INFORMATION facts;
    SIZE_T length = VirtualQuery(view, &facts, sizeof(facts));
    if (length == 0) return GetLastError();
    if (length != sizeof(facts) || facts.BaseAddress != view || facts.AllocationBase != view
        || facts.RegionSize < HWT_MAILBOX_BYTES || facts.State != MEM_COMMIT
        || facts.Type != MEM_MAPPED || facts.Protect != protection) return ERROR_INVALID_DATA;
    return ERROR_SUCCESS;
}

DWORD hwt_windows_mailbox_take(struct hwt_windows_mailbox *owner, HANDLE *deadline, HANDLE *phase,
    const unsigned char startup[16], uint64_t frequency, int64_t startup_deadline)
{
    if (owner->facts.adoption_claimed || owner->facts.closed) return ERROR_ALREADY_EXISTS;
    owner->facts.adoption_claimed = true;
    if (deadline == NULL || phase == NULL || deadline == phase) return owner->facts.setup_error = ERROR_INVALID_PARAMETER;
    const HANDLE offered_deadline = *deadline, offered_phase = *phase;
    *deadline = NULL;
    *phase = NULL;
    if (ordinary_handle(offered_deadline)) owner->deadline_handle = offered_deadline;
    if (ordinary_handle(offered_phase) && offered_phase != offered_deadline) owner->phase_handle = offered_phase;
    owner->facts.handles_taken = owner->deadline_handle != NULL || owner->phase_handle != NULL;
    if (owner->deadline_handle == NULL || owner->phase_handle == NULL) return owner->facts.setup_error = ERROR_INVALID_HANDLE;
    if (!owner->facts.platform_supported) return owner->facts.setup_error = ERROR_NOT_SUPPORTED;

    DWORD failure = check_access(owner, owner->deadline_handle, SECTION_MAP_READ);
    if (failure == ERROR_SUCCESS) failure = check_access(owner, owner->phase_handle, SECTION_MAP_READ | SECTION_MAP_WRITE);
    if (failure != ERROR_SUCCESS) return owner->facts.setup_error = failure;

    owner->deadline_view = mailbox_map(owner->deadline_handle, FILE_MAP_READ, 0, 0, HWT_MAILBOX_BYTES);
    if (owner->deadline_view == NULL) return owner->facts.setup_error = GetLastError();
    failure = check_view(owner->deadline_view, PAGE_READONLY);
    if (failure != ERROR_SUCCESS) return owner->facts.setup_error = failure;

    owner->phase_view = mailbox_map(owner->phase_handle, FILE_MAP_WRITE, 0, 0, HWT_MAILBOX_BYTES);
    if (owner->phase_view == NULL) return owner->facts.setup_error = GetLastError();
    failure = check_view(owner->phase_view, PAGE_READWRITE);
    if (failure != ERROR_SUCCESS) return owner->facts.setup_error = failure;

    struct hwt_mailbox_view mapped = { owner->deadline_view, owner->phase_view };
    if (!hwt_mailbox_validate(mapped, startup, frequency, startup_deadline))
        return owner->facts.setup_error = ERROR_INVALID_DATA;
    owner->facts.header_valid = true;
    return ERROR_SUCCESS;
}

struct hwt_mailbox_view hwt_windows_mailbox_view(const struct hwt_windows_mailbox *owner)
{
    if (!owner->facts.header_valid || owner->facts.closed) return (struct hwt_mailbox_view) { NULL, NULL };
    return (struct hwt_mailbox_view) { owner->deadline_view, owner->phase_view };
}

static void unknown_resource(struct hwt_windows_mailbox *owner, bool mapping, uintptr_t resource, DWORD error)
{
    unsigned index = owner->facts.unknown_resources++;
    owner->unknown[index].mapping = mapping;
    owner->unknown[index].resource = resource;
    owner->unknown[index].error = error;
}

static void unmap_once(struct hwt_windows_mailbox *owner, void **slot)
{
    void *address = *slot;
    *slot = NULL;
    if (address != NULL && !mailbox_unmap(address)) {
        DWORD error = GetLastError();
        if (owner->facts.unmap_error == ERROR_SUCCESS) owner->facts.unmap_error = error;
        unknown_resource(owner, true, (uintptr_t)address, error);
    }
}

static void close_once(struct hwt_windows_mailbox *owner, HANDLE *slot)
{
    HANDLE handle = *slot;
    *slot = NULL;
    if (handle != NULL && !mailbox_close(handle)) {
        DWORD error = GetLastError();
        if (owner->facts.close_error == ERROR_SUCCESS) owner->facts.close_error = error;
        unknown_resource(owner, false, (uintptr_t)handle, error);
    }
}

DWORD hwt_windows_mailbox_close(struct hwt_windows_mailbox *owner)
{
    owner->facts.closed = true;
    unmap_once(owner, &owner->phase_view);
    unmap_once(owner, &owner->deadline_view);
    close_once(owner, &owner->phase_handle);
    close_once(owner, &owner->deadline_handle);
    owner->facts.released = owner->facts.unknown_resources == 0;
    return owner->facts.unmap_error != ERROR_SUCCESS ? owner->facts.unmap_error : owner->facts.close_error;
}

DWORD hwt_windows_mailbox_destroy(struct hwt_windows_mailbox *owner)
{
    if (!owner->facts.closed || !owner->facts.released) return ERROR_BUSY;
    free(owner);
    return ERROR_SUCCESS;
}
