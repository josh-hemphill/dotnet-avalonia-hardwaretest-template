#define _WIN32_WINNT 0x0A00
#define WIN32_LEAN_AND_MEAN
#include "worker_child_windows.h"
#include <stdlib.h>
#include <wchar.h>

#ifdef HWT_NATIVE_TEST
/* Statically linked fault fixtures only; absent from the production build. */
extern BOOL hwt_test_create_pipe(PHANDLE, PHANDLE, LPSECURITY_ATTRIBUTES, DWORD);
extern BOOL hwt_test_heap_free(HANDLE, DWORD, LPVOID);
extern DWORD hwt_test_resume_thread(HANDLE);
extern BOOL hwt_test_exit_code(HANDLE, LPDWORD);
#define child_create_pipe hwt_test_create_pipe
#define child_heap_free hwt_test_heap_free
#define child_resume_thread hwt_test_resume_thread
#define child_exit_code hwt_test_exit_code
#else
#define child_create_pipe CreatePipe
#define child_heap_free HeapFree
#define child_resume_thread ResumeThread
#define child_exit_code GetExitCodeProcess
#endif

struct hwt_windows_child {
    PROCESS_INFORMATION process;
    HANDLE input_write, output_read, error_read;
    HANDLE input_read, output_write, error_write;
    LPPROC_THREAD_ATTRIBUTE_LIST attributes;
    bool attributes_initialized, attribute_free_unknown;
    struct hwt_windows_facts facts;
    struct { HANDLE handle; DWORD error; } unknown_close[8];
};

struct hwt_windows_child *hwt_windows_child_prepare(void)
{
    return calloc(1, sizeof(struct hwt_windows_child));
}

struct hwt_windows_facts hwt_windows_child_snapshot(const struct hwt_windows_child *child)
{
    struct hwt_windows_facts facts = child->facts;
    facts.identity_retained = facts.created && child->process.hProcess != NULL;
    return facts;
}

static void close_one(HANDLE *slot, struct hwt_windows_child *child)
{
    HANDLE handle = *slot;
    *slot = NULL;
    if (handle != NULL && !CloseHandle(handle)) {
        DWORD error = GetLastError();
        if (child->facts.close_error == ERROR_SUCCESS) child->facts.close_error = error;
        unsigned index = child->facts.unknown_closes++;
        if (index < sizeof(child->unknown_close) / sizeof(child->unknown_close[0])) {
            child->unknown_close[index].handle = handle;
            child->unknown_close[index].error = error;
        }
        /* Never retry a slot whose close may already have released it. */
    }
}

static DWORD make_pipe(HANDLE *read_end, HANDLE *write_end, HANDLE *parent_end)
{
    SECURITY_ATTRIBUTES security = { sizeof(security), NULL, TRUE };
    HANDLE temporary_read = NULL, temporary_write = NULL;
    /* CreatePipe explicitly leaves BOTH outputs indeterminate on failure.
     * Never publish or close their values until successful transfer. */
    if (!child_create_pipe(&temporary_read, &temporary_write, &security, 0)) return GetLastError();
    *read_end = temporary_read;
    *write_end = temporary_write;
    if (!SetHandleInformation(*parent_end, HANDLE_FLAG_INHERIT, 0)) return GetLastError();
    return ERROR_SUCCESS;
}

static bool absolute_image(const wchar_t *image)
{
    if (image == NULL || image[0] == L'\0') return false;
    if (image[0] == L'\\' && image[1] == L'\\' && image[2] != L'\0') return true;
    return ((image[0] >= L'A' && image[0] <= L'Z') || (image[0] >= L'a' && image[0] <= L'z'))
        && image[1] == L':' && (image[2] == L'\\' || image[2] == L'/');
}

static void release_attributes(struct hwt_windows_child *child)
{
    if (child->attribute_free_unknown) return;
    if (child->attributes_initialized) {
        DeleteProcThreadAttributeList(child->attributes);
        child->attributes_initialized = false;
    }
    if (child->attributes != NULL) {
        if (!child_heap_free(GetProcessHeap(), 0, child->attributes)) {
            /* HeapFree does not define GetLastError. Keep a fixed failure. */
            if (child->facts.close_error == ERROR_SUCCESS) child->facts.close_error = ERROR_INVALID_DATA;
            child->facts.unknown_closes++;
            child->attribute_free_unknown = true;
            return; /* Retain the exact pointer; do not retry ambiguous free. */
        }
        child->attributes = NULL;
    }
}

DWORD hwt_windows_child_launch(struct hwt_windows_child *child,
    const wchar_t *image, wchar_t *command_line, const wchar_t *environment,
    const wchar_t *directory)
{
    if (child->facts.launch_claimed) return ERROR_ALREADY_EXISTS;
    child->facts.launch_claimed = true;
    DWORD failure = ERROR_SUCCESS;
    STARTUPINFOEXW startup;
    SIZE_T attribute_bytes = 0;
    HANDLE inherited[3];
    ZeroMemory(&startup, sizeof(startup));
    if (!absolute_image(image) || command_line == NULL || command_line[0] == L'\0'
        || environment == NULL || directory == NULL || !absolute_image(directory)) {
        failure = ERROR_INVALID_PARAMETER;
        goto finished;
    }
    /* Caller owns validated finite UTF-16 buffers; Windows rejects oversized
     * command/environment blocks. No allocations follow successful birth. */
    failure = make_pipe(&child->input_read, &child->input_write, &child->input_write);
    if (failure != ERROR_SUCCESS) goto finished;
    failure = make_pipe(&child->output_read, &child->output_write, &child->output_read);
    if (failure != ERROR_SUCCESS) goto finished;
    failure = make_pipe(&child->error_read, &child->error_write, &child->error_read);
    if (failure != ERROR_SUCCESS) goto finished;

    SetLastError(ERROR_SUCCESS);
    BOOL sized = InitializeProcThreadAttributeList(NULL, 1, 0, &attribute_bytes);
    DWORD size_error = GetLastError();
    if (sized || size_error != ERROR_INSUFFICIENT_BUFFER || attribute_bytes == 0) {
        failure = !sized && size_error != ERROR_SUCCESS ? size_error : ERROR_INVALID_DATA;
        goto finished;
    }
    child->attributes = HeapAlloc(GetProcessHeap(), 0, attribute_bytes);
    if (child->attributes == NULL) { failure = ERROR_NOT_ENOUGH_MEMORY; goto finished; }
    if (!InitializeProcThreadAttributeList(child->attributes, 1, 0, &attribute_bytes)) {
        failure = GetLastError(); goto finished;
    }
    child->attributes_initialized = true;
    inherited[0] = child->input_read;
    inherited[1] = child->output_write;
    inherited[2] = child->error_write;
    if (!UpdateProcThreadAttribute(child->attributes, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
        inherited, sizeof(inherited), NULL, NULL)) {
        failure = GetLastError(); goto finished;
    }
    startup.StartupInfo.cb = sizeof(startup);
    startup.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
    startup.StartupInfo.hStdInput = child->input_read;
    startup.StartupInfo.hStdOutput = child->output_write;
    startup.StartupInfo.hStdError = child->error_write;
    startup.lpAttributeList = child->attributes;
    /* Only this isolated native supervisor uses these temporary inheritable
     * handles. All its native child creation is serialized by its controller. */
    if (!CreateProcessW(image, command_line, NULL, NULL, TRUE,
        CREATE_SUSPENDED | CREATE_UNICODE_ENVIRONMENT | EXTENDED_STARTUPINFO_PRESENT | CREATE_NO_WINDOW,
        (LPVOID)environment, directory, &startup.StartupInfo, &child->process)) {
        failure = GetLastError();
        /* Successful output is the only authority. Unexpected partial output
         * is retained as unknown, never reopened, resumed or targeted. */
        if (child->process.hProcess != NULL || child->process.hThread != NULL
            || child->process.dwProcessId != 0 || child->process.dwThreadId != 0)
            child->facts.birth_unknown = true;
        goto finished;
    }
    /* Exact handles are already in the prepared owner before any later call. */
    child->facts.created = true;
finished:
    close_one(&child->input_read, child);
    close_one(&child->output_write, child);
    close_one(&child->error_write, child);
    release_attributes(child);
    child->facts.launch_error = failure;
    return failure != ERROR_SUCCESS ? failure : child->facts.close_error;
}

DWORD hwt_windows_child_resume(struct hwt_windows_child *child)
{
    if (!child->facts.created || child->facts.birth_unknown || child->process.hThread == NULL
        || child->facts.exit_observed || child->facts.resumed || child->facts.resume_error != ERROR_SUCCESS
        || child->facts.close_error != ERROR_SUCCESS) return ERROR_INVALID_STATE;
    DWORD previous = child_resume_thread(child->process.hThread);
    if (previous == (DWORD)-1) return child->facts.resume_error = GetLastError();
    /* Exclusive creator: anything other than exactly one prior suspension is
     * an ownership violation, even if the OS call changed the suspend count. */
    if (previous != 1) return child->facts.resume_error = ERROR_INVALID_STATE;
    child->facts.resumed = true;
    close_one(&child->process.hThread, child);
    return child->facts.close_error;
}

HANDLE hwt_windows_child_stream(const struct hwt_windows_child *child, enum hwt_windows_stream stream)
{
    switch (stream) {
        case HWT_WINDOWS_INPUT: return child->input_write;
        case HWT_WINDOWS_OUTPUT: return child->output_read;
        case HWT_WINDOWS_ERROR: return child->error_read;
        default: return NULL;
    }
}

enum hwt_windows_exit hwt_windows_child_poll_exit(struct hwt_windows_child *child)
{
    if (child->facts.exit_observed) return HWT_WINDOWS_EXITED;
    if (!child->facts.created || child->facts.birth_unknown || child->process.hProcess == NULL)
        return HWT_WINDOWS_UNKNOWN;
    DWORD result = WaitForSingleObject(child->process.hProcess, 0);
    if (result == WAIT_TIMEOUT) return HWT_WINDOWS_PENDING;
    if (result != WAIT_OBJECT_0) {
        child->facts.observation_error = result == WAIT_FAILED ? GetLastError() : ERROR_INVALID_DATA;
        return HWT_WINDOWS_UNKNOWN;
    }
    child->facts.exit_observed = true;
    DWORD status;
    if (child_exit_code(child->process.hProcess, &status)) {
        child->facts.status = status;
        child->facts.status_known = true;
    } else child->facts.observation_error = GetLastError();
    return HWT_WINDOWS_EXITED; /* Status-query failure cannot erase exact exit. */
}

DWORD hwt_windows_child_terminate(struct hwt_windows_child *child)
{
    if (!child->facts.created || child->facts.birth_unknown || child->process.hProcess == NULL)
        return ERROR_INVALID_STATE;
    return TerminateProcess(child->process.hProcess, 137) ? ERROR_SUCCESS : GetLastError();
}

DWORD hwt_windows_child_close_input(struct hwt_windows_child *child)
{
    if (!child->facts.created || child->facts.birth_unknown) return ERROR_INVALID_STATE;
    close_one(&child->input_write, child);
    return child->facts.close_error;
}

DWORD hwt_windows_child_close(struct hwt_windows_child *child)
{
    if (child->facts.birth_unknown || (child->facts.created && !child->facts.exit_observed)) return ERROR_BUSY;
    child->facts.launch_claimed = true;
    close_one(&child->input_write, child);
    close_one(&child->output_read, child);
    close_one(&child->error_read, child);
    close_one(&child->input_read, child);
    close_one(&child->output_write, child);
    close_one(&child->error_write, child);
    close_one(&child->process.hThread, child);
    close_one(&child->process.hProcess, child);
    release_attributes(child);
    return child->facts.close_error;
}

DWORD hwt_windows_child_destroy(struct hwt_windows_child *child)
{
    if (!child->facts.launch_claimed || child->facts.birth_unknown || child->facts.unknown_closes != 0
        || child->process.hProcess != NULL || child->process.hThread != NULL
        || child->input_write != NULL || child->output_read != NULL || child->error_read != NULL
        || child->input_read != NULL || child->output_write != NULL || child->error_write != NULL
        || child->attributes != NULL) return ERROR_BUSY;
    free(child);
    return ERROR_SUCCESS;
}
