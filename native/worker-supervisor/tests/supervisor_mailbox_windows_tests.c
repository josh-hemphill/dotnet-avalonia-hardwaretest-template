#define _WIN32_WINNT 0x0A00
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include "../supervisor_mailbox.h"
#include <stdio.h>
#include <stdlib.h>

#define CHECK(value) do { if (!(value)) { \
    fprintf(stderr, "%s:%d: %s (win32=%lu)\n", __FILE__, __LINE__, #value, GetLastError()); exit(1); } } while (0)

void hwt_mailbox_platform_tests(void)
{
    HANDLE deadline = CreateFileMappingW(INVALID_HANDLE_VALUE, NULL, PAGE_READWRITE, 0, HWT_MAILBOX_BYTES, NULL);
    HANDLE phase = CreateFileMappingW(INVALID_HANDLE_VALUE, NULL, PAGE_READWRITE, 0, HWT_MAILBOX_BYTES, NULL);
    CHECK(deadline != NULL && phase != NULL);
    struct hwt_deadline_page *root_deadline = MapViewOfFile(deadline, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, HWT_MAILBOX_BYTES);
    struct hwt_phase_page *root_phase = MapViewOfFile(phase, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, HWT_MAILBOX_BYTES);
    CHECK(root_deadline != NULL && root_phase != NULL);
    unsigned char identity[16] = { 42 };
    CHECK(hwt_mailbox_initialize(root_deadline, root_phase, identity, 10000000, 500));
    HANDLE read_only = NULL;
    CHECK(DuplicateHandle(GetCurrentProcess(), deadline, GetCurrentProcess(), &read_only, FILE_MAP_READ, FALSE, 0));
    const struct hwt_deadline_page *native_deadline = MapViewOfFile(read_only, FILE_MAP_READ, 0, 0, HWT_MAILBOX_BYTES);
    CHECK(native_deadline != NULL);
    SetLastError(ERROR_SUCCESS);
    void *forbidden = MapViewOfFile(read_only, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, HWT_MAILBOX_BYTES);
    CHECK(forbidden == NULL && GetLastError() == ERROR_ACCESS_DENIED);
    DWORD flags;
    CHECK(GetHandleInformation(read_only, &flags) && (flags & HANDLE_FLAG_INHERIT) == 0);
    struct hwt_phase_page *native_phase = MapViewOfFile(phase, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, HWT_MAILBOX_BYTES);
    CHECK(native_phase != NULL);
    struct hwt_mailbox_view native = { native_deadline, native_phase };
    struct hwt_mailbox_view root = { root_deadline, root_phase };
    CHECK(hwt_mailbox_validate(native, identity, 10000000, 500));
    CHECK(hwt_mailbox_commit(native, HWT_PHASE_ACTOR_NATIVE, HWT_PHASE_NATIVE_EXACT_EXIT).phase == HWT_PHASE_NATIVE_EXACT_EXIT);
    CHECK(hwt_mailbox_read(root).phase == HWT_PHASE_NATIVE_EXACT_EXIT);
    CHECK(hwt_mailbox_root_retire(root_deadline, 700, true));
    CHECK(hwt_mailbox_read(native).earliest_retirement == 700 && hwt_mailbox_read(native).ordinary_cut);
    CHECK(hwt_mailbox_root_retire(root_deadline, 600, false));
    CHECK(hwt_mailbox_read(native).earliest_retirement == 600 && hwt_mailbox_read(native).ordinary_cut);
    CHECK(UnmapViewOfFile(native_phase)); CHECK(UnmapViewOfFile(native_deadline));
    CHECK(UnmapViewOfFile(root_phase)); CHECK(UnmapViewOfFile(root_deadline));
    CHECK(CloseHandle(read_only)); CHECK(CloseHandle(phase)); CHECK(CloseHandle(deadline));
}
