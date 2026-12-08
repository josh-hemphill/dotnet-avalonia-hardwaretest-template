#define _WIN32_WINNT 0x0A00
#define WIN32_LEAN_AND_MEAN
#include "../worker_child_windows.h"
#include <stdio.h>
#include <stdlib.h>
#include <stdint.h>
#include <string.h>
#include <wchar.h>

static wchar_t executable[32768], directory[32768];
static const wchar_t environment[] = L"HWT_NATIVE_FIXTURE=1\0";
static HANDLE fixture_job;

#ifdef HWT_NATIVE_TEST
static unsigned pipe_calls, fail_pipe_call, heap_free_calls;
static bool fail_heap_free, fail_resume, fail_exit_code;
static HANDLE unrelated_pipe_sentinel;
BOOL hwt_test_create_pipe(PHANDLE read_end, PHANDLE write_end, LPSECURITY_ATTRIBUTES security, DWORD size)
{
    if (++pipe_calls == fail_pipe_call) {
        *read_end = *write_end = unrelated_pipe_sentinel;
        SetLastError(ERROR_ACCESS_DENIED);
        return FALSE;
    }
    return CreatePipe(read_end, write_end, security, size);
}
BOOL hwt_test_heap_free(HANDLE heap, DWORD flags, LPVOID memory)
{
    ++heap_free_calls;
    return fail_heap_free ? FALSE : HeapFree(heap, flags, memory);
}
DWORD hwt_test_resume_thread(HANDLE thread)
{
    if (fail_resume) { SetLastError(ERROR_ACCESS_DENIED); return (DWORD)-1; }
    return ResumeThread(thread);
}
BOOL hwt_test_exit_code(HANDLE process, LPDWORD code)
{
    if (fail_exit_code) { SetLastError(ERROR_ACCESS_DENIED); return FALSE; }
    return GetExitCodeProcess(process, code);
}
#endif

#define CHECK(value) do { if (!(value)) { \
    fprintf(stderr, "%s:%d: %s (win32=%lu)\n", __FILE__, __LINE__, #value, GetLastError()); \
    fflush(stderr); ExitProcess(1); } } while (0)

static void owned_fixture_job(void)
{
    fixture_job = CreateJobObjectW(NULL, NULL);
    CHECK(fixture_job != NULL);
    JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits;
    ZeroMemory(&limits, sizeof(limits));
    limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
    CHECK(SetInformationJobObject(fixture_job, JobObjectExtendedLimitInformation, &limits, sizeof(limits)));
    CHECK(AssignProcessToJobObject(fixture_job, GetCurrentProcess()));
    /* The unnamed noninherited handle remains owned until process exit. Thus
     * timeout/failure of this fixture kills its entire nested native test job.
     * This is fixture containment, not production proof or targeted exit. */
}

static void write_all(HANDLE handle, const void *bytes, DWORD count)
{
    DWORD offset = 0;
    while (offset < count) {
        DWORD written = 0;
        CHECK(WriteFile(handle, (const unsigned char *)bytes + offset, count - offset, &written, NULL));
        CHECK(written > 0);
        offset += written;
    }
}

static void read_exact(HANDLE handle, void *bytes, DWORD count)
{
    DWORD offset = 0;
    ULONGLONG deadline = GetTickCount64() + 5000;
    while (offset < count) {
        CHECK(GetTickCount64() < deadline);
        DWORD available = 0;
        CHECK(PeekNamedPipe(handle, NULL, 0, NULL, &available, NULL));
        if (available == 0) { Sleep(1); continue; }
        DWORD received = 0, needed = count - offset;
        CHECK(ReadFile(handle, (unsigned char *)bytes + offset,
            available < needed ? available : needed, &received, NULL));
        CHECK(received > 0);
        offset += received;
    }
}

static void exit_observed(struct hwt_windows_child *child)
{
    ULONGLONG deadline = GetTickCount64() + 5000;
    enum hwt_windows_exit state;
    do {
        state = hwt_windows_child_poll_exit(child);
        if (state == HWT_WINDOWS_PENDING) { CHECK(GetTickCount64() < deadline); Sleep(1); }
    } while (state == HWT_WINDOWS_PENDING);
    CHECK(state == HWT_WINDOWS_EXITED);
    CHECK(hwt_windows_child_snapshot(child).exit_observed);
}

static void drain(HANDLE handle)
{
    unsigned char bytes[256];
    ULONGLONG deadline = GetTickCount64() + 5000;
    for (;;) {
        CHECK(GetTickCount64() < deadline);
        DWORD available = 0;
        if (!PeekNamedPipe(handle, NULL, 0, NULL, &available, NULL)) {
            CHECK(GetLastError() == ERROR_BROKEN_PIPE); return;
        }
        if (available == 0) { Sleep(1); continue; }
        DWORD received = 0;
        CHECK(ReadFile(handle, bytes, available < sizeof(bytes) ? available : (DWORD)sizeof(bytes), &received, NULL));
        CHECK(received != 0);
    }
}

static struct hwt_windows_child *launch(const wchar_t *mode, const wchar_t *extra)
{
    struct hwt_windows_child *child = hwt_windows_child_prepare();
    CHECK(child != NULL);
    wchar_t command[32768];
    CHECK(swprintf_s(command, sizeof(command) / sizeof(command[0]), L"\"%ls\" %ls %ls", executable, mode,
        extra == NULL ? L"" : extra) > 0);
    CHECK(hwt_windows_child_launch(child, executable, command, environment, directory) == ERROR_SUCCESS);
    struct hwt_windows_facts facts = hwt_windows_child_snapshot(child);
    CHECK(facts.created && facts.identity_retained && !facts.resumed && !facts.birth_unknown);
    CHECK(hwt_windows_child_poll_exit(child) == HWT_WINDOWS_PENDING);
    CHECK(hwt_windows_child_close(child) == ERROR_BUSY);
    return child;
}

static void ready(struct hwt_windows_child *child)
{
    CHECK(hwt_windows_child_resume(child) == ERROR_SUCCESS);
    CHECK(hwt_windows_child_resume(child) == ERROR_INVALID_STATE);
    char marker[5];
    read_exact(hwt_windows_child_stream(child, HWT_WINDOWS_OUTPUT), marker, sizeof(marker));
    CHECK(memcmp(marker, "ready", sizeof(marker)) == 0);
}

static void close_child(struct hwt_windows_child *child)
{
    exit_observed(child);
    drain(hwt_windows_child_stream(child, HWT_WINDOWS_OUTPUT));
    drain(hwt_windows_child_stream(child, HWT_WINDOWS_ERROR));
    CHECK(hwt_windows_child_close(child) == ERROR_SUCCESS);
    CHECK(!hwt_windows_child_snapshot(child).identity_retained);
    CHECK(hwt_windows_child_stream(child, HWT_WINDOWS_INPUT) == NULL);
    CHECK(hwt_windows_child_stream(child, HWT_WINDOWS_OUTPUT) == NULL);
    CHECK(hwt_windows_child_stream(child, HWT_WINDOWS_ERROR) == NULL);
    CHECK(hwt_windows_child_destroy(child) == ERROR_SUCCESS);
}

static void empty_and_invalid(void)
{
    struct hwt_windows_child *child = hwt_windows_child_prepare(); CHECK(child != NULL);
    CHECK(hwt_windows_child_destroy(child) == ERROR_BUSY);
    CHECK(hwt_windows_child_close_input(child) == ERROR_INVALID_STATE);
    CHECK(hwt_windows_child_terminate(child) == ERROR_INVALID_STATE);
    CHECK(hwt_windows_child_resume(child) == ERROR_INVALID_STATE);
    CHECK(hwt_windows_child_close(child) == ERROR_SUCCESS);
    wchar_t command[] = L"unused";
    CHECK(hwt_windows_child_launch(child, executable, command, environment, directory) == ERROR_ALREADY_EXISTS);
    CHECK(hwt_windows_child_destroy(child) == ERROR_SUCCESS);
    child = hwt_windows_child_prepare(); CHECK(child != NULL);
    CHECK(hwt_windows_child_launch(child, L"relative.exe", command, environment, directory) == ERROR_INVALID_PARAMETER);
    CHECK(!hwt_windows_child_snapshot(child).created);
    CHECK(hwt_windows_child_launch(child, executable, command, environment, directory) == ERROR_ALREADY_EXISTS);
    CHECK(hwt_windows_child_snapshot(child).launch_error == ERROR_INVALID_PARAMETER);
    CHECK(hwt_windows_child_close(child) == ERROR_SUCCESS);
    CHECK(hwt_windows_child_destroy(child) == ERROR_SUCCESS);
}

static void binary_and_graceful(void)
{
    struct hwt_windows_child *child = launch(L"--fixture", NULL); ready(child);
    CHECK(hwt_windows_child_poll_exit(child) == HWT_WINDOWS_PENDING);
    write_all(hwt_windows_child_stream(child, HWT_WINDOWS_INPUT), "E", 1);
    unsigned char actual[6], expected[] = { 'd', 'o', 'n', 'e', 0, 255 };
    read_exact(hwt_windows_child_stream(child, HWT_WINDOWS_OUTPUT), actual, sizeof(actual));
    CHECK(memcmp(actual, expected, sizeof(actual)) == 0);
    char error_bytes[3];
    read_exact(hwt_windows_child_stream(child, HWT_WINDOWS_ERROR), error_bytes, sizeof(error_bytes));
    CHECK(memcmp(error_bytes, "err", sizeof(error_bytes)) == 0);
    exit_observed(child);
    CHECK(hwt_windows_child_snapshot(child).status_known && hwt_windows_child_snapshot(child).status == 7);
    close_child(child);
}

static void exact_kill(void)
{
    struct hwt_windows_child *child = launch(L"--fixture", NULL); ready(child);
    CHECK(hwt_windows_child_terminate(child) == ERROR_SUCCESS);
    CHECK(!hwt_windows_child_snapshot(child).exit_observed);
    exit_observed(child);
    CHECK(hwt_windows_child_snapshot(child).status_known && hwt_windows_child_snapshot(child).status == 137);
    close_child(child);
}

static void suspended_kill(void)
{
    struct hwt_windows_child *child = launch(L"--fixture", NULL);
    CHECK(!hwt_windows_child_snapshot(child).resumed);
    CHECK(hwt_windows_child_terminate(child) == ERROR_SUCCESS);
    exit_observed(child);
    CHECK(!hwt_windows_child_snapshot(child).resumed);
    close_child(child);
}

static void independent_targets(void)
{
    struct hwt_windows_child *first = launch(L"--fixture", NULL); ready(first);
    struct hwt_windows_child *second = launch(L"--fixture", NULL); ready(second);
    CHECK(hwt_windows_child_terminate(first) == ERROR_SUCCESS); exit_observed(first);
    CHECK(hwt_windows_child_poll_exit(second) == HWT_WINDOWS_PENDING);
    write_all(hwt_windows_child_stream(second, HWT_WINDOWS_INPUT), "E", 1);
    exit_observed(second); CHECK(hwt_windows_child_snapshot(second).status == 7);
    close_child(first); close_child(second);
}

static void no_child_failure(void)
{
    struct hwt_windows_child *child = hwt_windows_child_prepare(); CHECK(child != NULL);
    wchar_t command[] = L"missing-image";
    wchar_t missing[32768];
    CHECK(swprintf_s(missing, sizeof(missing) / sizeof(missing[0]), L"%ls\\missing-hwt-image.exe", directory) > 0);
    CHECK(hwt_windows_child_launch(child, missing, command, environment, directory) == ERROR_FILE_NOT_FOUND);
    struct hwt_windows_facts facts = hwt_windows_child_snapshot(child);
    CHECK(!facts.created && !facts.birth_unknown && !facts.identity_retained);
    CHECK(hwt_windows_child_close(child) == ERROR_SUCCESS);
    CHECK(hwt_windows_child_destroy(child) == ERROR_SUCCESS);
}

static void exit_code_259_is_terminal(void)
{
    struct hwt_windows_child *child = launch(L"--exit259", NULL);
    CHECK(hwt_windows_child_resume(child) == ERROR_SUCCESS); exit_observed(child);
    CHECK(hwt_windows_child_snapshot(child).status_known && hwt_windows_child_snapshot(child).status == STILL_ACTIVE);
    close_child(child);
}

static void inheritance_whitelist(void)
{
    SECURITY_ATTRIBUTES security = { sizeof(security), NULL, TRUE };
    HANDLE sentinel = CreateEventW(&security, TRUE, FALSE, NULL); CHECK(sentinel != NULL);
    wchar_t argument[32];
    CHECK(swprintf_s(argument, sizeof(argument) / sizeof(argument[0]), L"%llu", (unsigned long long)(uintptr_t)sentinel) > 0);
    struct hwt_windows_child *child = launch(L"--not-inherited", argument);
    CHECK(hwt_windows_child_resume(child) == ERROR_SUCCESS); exit_observed(child);
    CHECK(hwt_windows_child_snapshot(child).status_known && hwt_windows_child_snapshot(child).status == 0);
    CHECK(WaitForSingleObject(sentinel, 0) == WAIT_TIMEOUT);
    CHECK(CloseHandle(sentinel)); close_child(child);
}

static void hard_input_close(void)
{
    struct hwt_windows_child *child = launch(L"--fixture", NULL); ready(child);
    CHECK(hwt_windows_child_close_input(child) == ERROR_SUCCESS);
    HANDLE unrelated = CreateEventW(NULL, TRUE, FALSE, NULL); CHECK(unrelated != NULL);
    CHECK(hwt_windows_child_close_input(child) == ERROR_SUCCESS);
    exit_observed(child); CHECK(hwt_windows_child_snapshot(child).status == 8);
    close_child(child);
    CHECK(SetEvent(unrelated)); CHECK(CloseHandle(unrelated));
}

static void without_parent_std_handles(void)
{
    DWORD kinds[] = { STD_INPUT_HANDLE, STD_OUTPUT_HANDLE, STD_ERROR_HANDLE };
    HANDLE saved[3];
    for (unsigned index = 0; index < 3; ++index) {
        saved[index] = GetStdHandle(kinds[index]); CHECK(SetStdHandle(kinds[index], NULL));
    }
    struct hwt_windows_child *child = launch(L"--fixture", NULL);
    for (unsigned index = 0; index < 3; ++index) CHECK(SetStdHandle(kinds[index], saved[index]));
    ready(child); write_all(hwt_windows_child_stream(child, HWT_WINDOWS_INPUT), "E", 1);
    close_child(child);
}

#ifdef HWT_NATIVE_TEST
static void failed_pipe_outputs_are_never_owned(void)
{
    unrelated_pipe_sentinel = CreateEventW(NULL, TRUE, FALSE, NULL);
    CHECK(unrelated_pipe_sentinel != NULL);
    for (unsigned failure = 1; failure <= 3; ++failure) {
        pipe_calls = 0; fail_pipe_call = failure;
        struct hwt_windows_child *child = hwt_windows_child_prepare(); CHECK(child != NULL);
        wchar_t command[] = L"unused";
        CHECK(hwt_windows_child_launch(child, executable, command, environment, directory) == ERROR_ACCESS_DENIED);
        struct hwt_windows_facts facts = hwt_windows_child_snapshot(child);
        CHECK(!facts.created && !facts.birth_unknown && !facts.identity_retained && facts.unknown_closes == 0);
        CHECK(SetEvent(unrelated_pipe_sentinel));
        CHECK(hwt_windows_child_close(child) == ERROR_SUCCESS);
        CHECK(hwt_windows_child_destroy(child) == ERROR_SUCCESS);
        CHECK(ResetEvent(unrelated_pipe_sentinel));
    }
    fail_pipe_call = 0;
    CHECK(CloseHandle(unrelated_pipe_sentinel)); unrelated_pipe_sentinel = NULL;
}

static void failed_heap_free_is_not_retried_or_forgotten(void)
{
    struct hwt_windows_child *child = hwt_windows_child_prepare(); CHECK(child != NULL);
    wchar_t command[] = L"missing-image", missing[32768];
    CHECK(swprintf_s(missing, sizeof(missing) / sizeof(missing[0]), L"%ls\\missing-hwt-image.exe", directory) > 0);
    unsigned before = heap_free_calls;
    fail_heap_free = true;
    CHECK(hwt_windows_child_launch(child, missing, command, environment, directory) == ERROR_FILE_NOT_FOUND);
    CHECK(heap_free_calls == before + 1);
    struct hwt_windows_facts facts = hwt_windows_child_snapshot(child);
    CHECK(!facts.created && facts.close_error == ERROR_INVALID_DATA && facts.unknown_closes == 1);
    fail_heap_free = false;
    CHECK(hwt_windows_child_close(child) == ERROR_INVALID_DATA);
    CHECK(heap_free_calls == before + 1);
    CHECK(hwt_windows_child_destroy(child) == ERROR_BUSY);
    /* This dedicated native fault fixture intentionally exits with the exact
     * retained unresolved allocation. It does not claim release or reuse. */
}

static void failed_real_close_preserves_unknown_obligation(void)
{
    struct hwt_windows_child *child = launch(L"--fixture", NULL); ready(child);
    HANDLE protected_handle = hwt_windows_child_stream(child, HWT_WINDOWS_INPUT);
    CHECK(SetHandleInformation(protected_handle, HANDLE_FLAG_PROTECT_FROM_CLOSE, HANDLE_FLAG_PROTECT_FROM_CLOSE));
    write_all(protected_handle, "E", 1); exit_observed(child);
    drain(hwt_windows_child_stream(child, HWT_WINDOWS_OUTPUT));
    drain(hwt_windows_child_stream(child, HWT_WINDOWS_ERROR));
    CHECK(hwt_windows_child_close(child) == ERROR_INVALID_HANDLE);
    struct hwt_windows_facts facts = hwt_windows_child_snapshot(child);
    CHECK(facts.unknown_closes == 1 && facts.close_error == ERROR_INVALID_HANDLE);
    CHECK(hwt_windows_child_stream(child, HWT_WINDOWS_INPUT) == NULL && !facts.identity_retained);
    CHECK(hwt_windows_child_close(child) == ERROR_INVALID_HANDLE);
    CHECK(hwt_windows_child_snapshot(child).unknown_closes == 1);
    CHECK(hwt_windows_child_destroy(child) == ERROR_BUSY);
    /* The native fixture owns this unresolved protected handle until exit. */
}

static void failed_resume_retains_exact_suspended_child(void)
{
    struct hwt_windows_child *child = launch(L"--fixture", NULL);
    fail_resume = true;
    CHECK(hwt_windows_child_resume(child) == ERROR_ACCESS_DENIED);
    fail_resume = false;
    struct hwt_windows_facts facts = hwt_windows_child_snapshot(child);
    CHECK(facts.created && facts.identity_retained && !facts.resumed && facts.resume_error == ERROR_ACCESS_DENIED);
    CHECK(hwt_windows_child_resume(child) == ERROR_INVALID_STATE);
    CHECK(hwt_windows_child_close(child) == ERROR_BUSY);
    CHECK(hwt_windows_child_terminate(child) == ERROR_SUCCESS);
    close_child(child);
}

static void failed_status_does_not_erase_positive_exit(void)
{
    struct hwt_windows_child *child = launch(L"--exit259", NULL);
    CHECK(hwt_windows_child_resume(child) == ERROR_SUCCESS);
    fail_exit_code = true; exit_observed(child); fail_exit_code = false;
    struct hwt_windows_facts facts = hwt_windows_child_snapshot(child);
    CHECK(facts.exit_observed && !facts.status_known && facts.observation_error == ERROR_ACCESS_DENIED);
    close_child(child);
}
#endif

int wmain(int argc, wchar_t **argv)
{
    if (argc > 1) {
        if (wcscmp(argv[1], L"--exit259") == 0) return 259;
        if (wcscmp(argv[1], L"--not-inherited") == 0 && argc == 3) {
            HANDLE forbidden = (HANDLE)(uintptr_t)_wcstoui64(argv[2], NULL, 10);
            /* Child handle values can alias unrelated newly-created objects.
             * The parent's actual event state is the oracle, not numeric-slot
             * validity. An inherited event would be signaled by this call. */
            (void)SetEvent(forbidden);
            return 0;
        }
        if (wcscmp(argv[1], L"--fixture") != 0) return 3;
        write_all(GetStdHandle(STD_OUTPUT_HANDLE), "ready", 5);
        unsigned char request; DWORD received = 0;
        if (!ReadFile(GetStdHandle(STD_INPUT_HANDLE), &request, 1, &received, NULL))
            return GetLastError() == ERROR_BROKEN_PIPE ? 8 : 4;
        if (received == 0) return 8;
        if (request != 'E') return 5;
        const unsigned char result[] = { 'd', 'o', 'n', 'e', 0, 255 };
        write_all(GetStdHandle(STD_ERROR_HANDLE), "err", 3);
        write_all(GetStdHandle(STD_OUTPUT_HANDLE), result, sizeof(result)); return 7;
    }
    DWORD length = GetModuleFileNameW(NULL, executable, sizeof(executable) / sizeof(executable[0]));
    CHECK(length > 0 && length < sizeof(executable) / sizeof(executable[0]));
    CHECK(GetCurrentDirectoryW(sizeof(directory) / sizeof(directory[0]), directory) > 0);
    owned_fixture_job();
    void (*cases[])(void) = { empty_and_invalid, binary_and_graceful, exact_kill, suspended_kill,
        independent_targets, no_child_failure, exit_code_259_is_terminal, inheritance_whitelist,
        hard_input_close, without_parent_std_handles };
    for (unsigned index = 0; index < sizeof(cases) / sizeof(cases[0]); ++index) {
        cases[index]();
        printf("PASS native-win-%02u\n", index + 1); fflush(stdout);
    }
#ifdef HWT_NATIVE_TEST
    failed_pipe_outputs_are_never_owned(); puts("PASS native-win-fault-01"); fflush(stdout);
    failed_heap_free_is_not_retried_or_forgotten(); puts("PASS native-win-fault-02"); fflush(stdout);
    failed_real_close_preserves_unknown_obligation(); puts("PASS native-win-fault-03"); fflush(stdout);
    failed_resume_retains_exact_suspended_child(); puts("PASS native-win-fault-04"); fflush(stdout);
    failed_status_does_not_erase_positive_exit(); puts("PASS native-win-fault-05"); fflush(stdout);
#endif
    return 0;
}
