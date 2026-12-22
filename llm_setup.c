#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#define _CRT_SECURE_NO_WARNINGS

#include <windows.h>
#include <winhttp.h>
#include <bcrypt.h>
#include <stdio.h>
#include <stdlib.h>
#include <stdint.h>
#include <stdarg.h>
#include <wchar.h>
#include <string.h>

#ifndef WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY
#define WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY 4
#endif

#pragma comment(lib, "winhttp.lib")
#pragma comment(lib, "bcrypt.lib")

#define PATH_CAP 32768
#define ENDPOINT_CAP 2048
#define URL_CAP 8192
#define HTTP_TIMEOUT_MS 20000
#define DOWNLOAD_CHUNK (64u * 1024u)

#ifndef FINEDU_QWEN_FILE
#define FINEDU_QWEN_FILE L"Qwen3-1.7B-Q4_K_M.gguf"
#endif
#ifndef FINEDU_QWEN_SIZE
#define FINEDU_QWEN_SIZE UINT64_C(1282439264)
#endif
#ifndef FINEDU_QWEN_SHA256
#define FINEDU_QWEN_SHA256 L"d2387ca2dbfee2ffabce7120d3770dadca0b293052bc2f0e138fdc940d9bc7b5"
#endif

static const WCHAR *const QWEN_REPO = L"ggml-org/Qwen3-1.7B-GGUF";
static const WCHAR *const QWEN_COMMIT = L"daeb8e2d528a760970442092f6bf1e55c3b659eb";
static const WCHAR *const QWEN_FILE = FINEDU_QWEN_FILE;
static const uint64_t QWEN_SIZE = FINEDU_QWEN_SIZE;
static const WCHAR *const QWEN_SHA256 = FINEDU_QWEN_SHA256;
static const WCHAR *const USER_AGENT = L"FinEdu-llm-setup/1.0";

static WCHAR g_root[PATH_CAP];
static WCHAR g_server_dir[PATH_CAP];
static WCHAR g_build_dir[PATH_CAP];
static WCHAR g_local_dir[PATH_CAP];
static WCHAR g_target[PATH_CAP];
static WCHAR g_worker[PATH_CAP];
static WCHAR g_endpoint[ENDPOINT_CAP];
static WCHAR g_qwen_url[URL_CAP];
static DWORD g_original_output_cp;
static DWORD g_original_input_cp;

static int fmtw(WCHAR *dst, size_t cap, const WCHAR *fmt, ...)
{
    va_list ap;
    int n;
    va_start(ap, fmt);
    n = _vsnwprintf_s(dst, cap, _TRUNCATE, fmt, ap);
    va_end(ap);
    return n;
}

static char *wide_to_utf8(const WCHAR *text)
{
    int need;
    char *buffer;
    if (!text) return NULL;
    need = WideCharToMultiByte(CP_UTF8, 0, text, -1, NULL, 0, NULL, NULL);
    if (need <= 0) return NULL;
    buffer = (char *)malloc((size_t)need);
    if (!buffer) return NULL;
    WideCharToMultiByte(CP_UTF8, 0, text, -1, buffer, need, NULL, NULL);
    return buffer;
}

static void wprint(const WCHAR *fmt, ...)
{
    va_list ap;
    int need;
    WCHAR *wide;
    char *utf8;
    va_start(ap, fmt);
    need = _vscwprintf(fmt, ap);
    va_end(ap);
    if (need < 0) return;
    wide = (WCHAR *)malloc(((size_t)need + 1u) * sizeof(WCHAR));
    if (!wide) return;
    va_start(ap, fmt);
    _vsnwprintf_s(wide, (size_t)need + 1u, _TRUNCATE, fmt, ap);
    va_end(ap);
    utf8 = wide_to_utf8(wide);
    free(wide);
    if (!utf8) return;
    fputs(utf8, stdout);
    free(utf8);
}

static void trim_w(WCHAR *text)
{
    size_t len;
    WCHAR *start;
    if (!text) return;
    len = wcslen(text);
    while (len > 0 && iswspace(text[len - 1])) {
        text[--len] = L'\0';
    }
    start = text;
    while (*start && iswspace(*start)) start++;
    if (start != text) memmove(text, start, (wcslen(start) + 1u) * sizeof(WCHAR));
}

static void unquote_w(WCHAR *text)
{
    size_t len;
    trim_w(text);
    len = wcslen(text);
    if (len >= 2 && text[0] == L'"' && text[len - 1] == L'"') {
        memmove(text, text + 1, len - 1u);
        text[len - 2u] = L'\0';
        trim_w(text);
    }
}

/* Reads UTF-16 from an interactive console and UTF-8 (or ACP) bytes from a pipe. */
static BOOL read_line_w(WCHAR *buffer, size_t cap)
{
    HANDLE input;
    DWORD mode;
    DWORD got;
    if (!buffer || cap < 2u) return FALSE;
    input = GetStdHandle(STD_INPUT_HANDLE);
    fflush(stdout);
    if (GetConsoleMode(input, &mode)) {
        if (!ReadConsoleW(input, buffer, (DWORD)(cap - 1u), &got, NULL)) return FALSE;
        if (got == 0) return FALSE;
        buffer[got] = L'\0';
        trim_w(buffer);
        return TRUE;
    }
    {
        char line[8192];
        size_t len = 0;
        BOOL eof = FALSE;
        for (;;) {
            char ch = 0;
            if (!ReadFile(input, &ch, 1, &got, NULL)) {
                eof = TRUE;
                break;
            }
            if (got == 0) {
                eof = TRUE;
                break;
            }
            if (ch == '\n') break;
            if (ch != '\r' && len + 1u < sizeof(line)) line[len++] = ch;
        }
        line[len] = '\0';
        if (eof && len == 0) return FALSE;
        got = (DWORD)MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, line, (int)len,
                                         buffer, (int)cap - 1);
        if (got == 0) {
            got = (DWORD)MultiByteToWideChar(CP_ACP, 0, line, (int)len,
                                             buffer, (int)cap - 1);
        }
        if (got == 0) {
            buffer[0] = L'\0';
            return TRUE;
        }
        buffer[got] = L'\0';
        trim_w(buffer);
        return TRUE;
    }
}

static BOOL prompt_yes_no(const WCHAR *prompt)
{
    WCHAR line[64];
    for (;;) {
        wprint(L"%ls", prompt);
        if (!read_line_w(line, ARRAYSIZE(line))) return FALSE;
        if (line[0] == L'Y' || line[0] == L'y') return TRUE;
        if (line[0] == L'N' || line[0] == L'n') return FALSE;
        wprint(L"请输入 Y 或 N。\n");
    }
}

static void wait_enter(void)
{
    WCHAR line[64];
    wprint(L"\n按回车键继续...");
    (void)read_line_w(line, ARRAYSIZE(line));
}

static BOOL path_exists(const WCHAR *path)
{
    return GetFileAttributesW(path) != INVALID_FILE_ATTRIBUTES;
}

static BOOL is_directory(const WCHAR *path)
{
    DWORD attrs = GetFileAttributesW(path);
    return attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0;
}

static BOOL get_file_size(const WCHAR *path, uint64_t *size_out)
{
    WIN32_FILE_ATTRIBUTE_DATA data;
    if (!GetFileAttributesExW(path, GetFileExInfoStandard, &data)) return FALSE;
    if (data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) {
        SetLastError(ERROR_DIRECTORY);
        return FALSE;
    }
    if (size_out) {
        *size_out = ((uint64_t)data.nFileSizeHigh << 32) | (uint64_t)data.nFileSizeLow;
    }
    return TRUE;
}

static BOOL setup_paths(void)
{
    WCHAR exe[PATH_CAP];
    DWORD n;
    WCHAR *slash;
    n = GetModuleFileNameW(NULL, exe, PATH_CAP);
    if (n == 0 || n >= PATH_CAP) {
        wprint(L"[错误] 无法确定程序所在目录。\n");
        return FALSE;
    }
    slash = wcsrchr(exe, L'\\');
    if (slash) {
        if (slash == exe + 2 && exe[1] == L':') {
            slash[1] = L'\0';
        } else {
            *slash = L'\0';
        }
    } else {
        wcscpy_s(exe, PATH_CAP, L".");
    }
    if (fmtw(g_root, PATH_CAP, L"%ls", exe) < 0) return FALSE;
    if (fmtw(g_server_dir, PATH_CAP, L"%ls\\server-c", g_root) < 0) return FALSE;
    if (fmtw(g_build_dir, PATH_CAP, L"%ls\\build", g_server_dir) < 0) return FALSE;
    if (fmtw(g_local_dir, PATH_CAP, L"%ls\\local", g_build_dir) < 0) return FALSE;
    if (fmtw(g_target, PATH_CAP, L"%ls\\model.gguf", g_local_dir) < 0) return FALSE;
    if (fmtw(g_worker, PATH_CAP, L"%ls\\finedu-local.exe", g_local_dir) < 0) return FALSE;
    if (!SetCurrentDirectoryW(g_root)) {
        wprint(L"[错误] 无法进入程序目录: \"%ls\"。\n", g_root);
        return FALSE;
    }
    return TRUE;
}

static BOOL init_settings(void)
{
    DWORD n;
    size_t len;
    n = GetEnvironmentVariableW(L"HF_ENDPOINT", g_endpoint, ENDPOINT_CAP);
    if (n == 0) {
        wcscpy_s(g_endpoint, ENDPOINT_CAP, L"https://hf-mirror.com");
    } else if (n >= ENDPOINT_CAP) {
        wprint(L"[错误] HF_ENDPOINT 环境变量过长。\n");
        return FALSE;
    }
    len = wcslen(g_endpoint);
    while (len > 0 && g_endpoint[len - 1u] == L'/') {
        g_endpoint[--len] = L'\0';
    }
    if (len == 0) {
        wcscpy_s(g_endpoint, ENDPOINT_CAP, L"https://hf-mirror.com");
    }
    if (fmtw(g_qwen_url, URL_CAP, L"%ls/%ls/resolve/%ls/%ls?download=true",
             g_endpoint, QWEN_REPO, QWEN_COMMIT, QWEN_FILE) < 0) {
        wprint(L"[错误] 模型下载地址过长，请检查 HF_ENDPOINT。\n");
        return FALSE;
    }
    return TRUE;
}

static BOOL endpoint_scheme_ok(void)
{
    return _wcsnicmp(g_endpoint, L"https://", 8) == 0 ||
           _wcsnicmp(g_endpoint, L"http://", 7) == 0;
}

static BOOL ensure_dir(const WCHAR *path)
{
    DWORD attrs = GetFileAttributesW(path);
    if (attrs != INVALID_FILE_ATTRIBUTES) {
        if (attrs & FILE_ATTRIBUTE_DIRECTORY) return TRUE;
        wprint(L"[错误] 路径已被同名文件占用，无法创建目录: \"%ls\"。\n", path);
        return FALSE;
    }
    if (!CreateDirectoryW(path, NULL)) {
        DWORD err = GetLastError();
        if (err != ERROR_ALREADY_EXISTS) {
            wprint(L"[错误] 无法创建目录 \"%ls\"（错误 %lu）。\n", path, (unsigned long)err);
            return FALSE;
        }
    }
    attrs = GetFileAttributesW(path);
    if (attrs == INVALID_FILE_ATTRIBUTES || !(attrs & FILE_ATTRIBUTE_DIRECTORY)) {
        wprint(L"[错误] 无法创建目录 \"%ls\"。\n", path);
        return FALSE;
    }
    return TRUE;
}

static BOOL ensure_local_dirs(void)
{
    return ensure_dir(g_server_dir) && ensure_dir(g_build_dir) && ensure_dir(g_local_dir);
}

static BOOL sha256_file(const WCHAR *path, WCHAR hex[65])
{
    HANDLE file = INVALID_HANDLE_VALUE;
    BCRYPT_ALG_HANDLE algorithm = NULL;
    BCRYPT_HASH_HANDLE hash = NULL;
    PBYTE object = NULL;
    PBYTE buffer = NULL;
    DWORD object_len = 0;
    DWORD result_len = 0;
    NTSTATUS status;
    BYTE digest[32];
    BOOL ok = FALSE;
    DWORD i;
    static const WCHAR digits[] = L"0123456789abcdef";

    memset(hex, 0, 65u * sizeof(WCHAR));
    file = CreateFileW(path, GENERIC_READ,
                       FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                       NULL, OPEN_EXISTING,
                       FILE_ATTRIBUTE_NORMAL | FILE_FLAG_SEQUENTIAL_SCAN, NULL);
    if (file == INVALID_HANDLE_VALUE) return FALSE;

    status = BCryptOpenAlgorithmProvider(&algorithm, BCRYPT_SHA256_ALGORITHM, NULL, 0);
    if (status < 0) goto cleanup;
    status = BCryptGetProperty(algorithm, BCRYPT_OBJECT_LENGTH, (PUCHAR)&object_len,
                               sizeof(object_len), &result_len, 0);
    if (status < 0) goto cleanup;
    object = (PBYTE)HeapAlloc(GetProcessHeap(), 0, object_len);
    if (!object) goto cleanup;
    status = BCryptCreateHash(algorithm, &hash, object, object_len, NULL, 0, 0);
    if (status < 0) goto cleanup;
    buffer = (PBYTE)malloc(1024u * 1024u);
    if (!buffer) goto cleanup;

    for (;;) {
        DWORD got = 0;
        if (!ReadFile(file, buffer, 1024u * 1024u, &got, NULL)) goto cleanup;
        if (got == 0) break;
        status = BCryptHashData(hash, buffer, got, 0);
        if (status < 0) goto cleanup;
    }
    status = BCryptFinishHash(hash, digest, (ULONG)sizeof(digest), 0);
    if (status < 0) goto cleanup;

    for (i = 0; i < 32; i++) {
        hex[i * 2] = digits[digest[i] >> 4];
        hex[i * 2 + 1] = digits[digest[i] & 0x0Fu];
    }
    ok = TRUE;

cleanup:
    if (buffer) free(buffer);
    if (hash) BCryptDestroyHash(hash);
    if (object) HeapFree(GetProcessHeap(), 0, object);
    if (algorithm) BCryptCloseAlgorithmProvider(algorithm, 0);
    if (file != INVALID_HANDLE_VALUE) CloseHandle(file);
    return ok;
}

static BOOL validate_gguf_file(const WCHAR *path)
{
    WIN32_FILE_ATTRIBUTE_DATA data;
    HANDLE file;
    BYTE header[8];
    DWORD got = 0;
    uint64_t size;
    unsigned int version;

    if (!GetFileAttributesExW(path, GetFileExInfoStandard, &data)) {
        wprint(L"[错误] 找不到 GGUF 文件: \"%ls\"\n", path);
        return FALSE;
    }
    if (data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) {
        wprint(L"[错误] 请选择 GGUF 文件，而不是目录: \"%ls\"\n", path);
        return FALSE;
    }
    size = ((uint64_t)data.nFileSizeHigh << 32) | (uint64_t)data.nFileSizeLow;
    if (size < 24) {
        wprint(L"[错误] 文件过小，不是有效的 GGUF 模型: \"%ls\"\n", path);
        return FALSE;
    }
    file = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                       NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (file == INVALID_HANDLE_VALUE) {
        wprint(L"[错误] 无法读取 GGUF 文件: \"%ls\"\n", path);
        return FALSE;
    }
    if (!ReadFile(file, header, 8, &got, NULL) || got != 8) {
        CloseHandle(file);
        wprint(L"[错误] 无法读取 GGUF 文件头: \"%ls\"\n", path);
        return FALSE;
    }
    CloseHandle(file);
    if (memcmp(header, "GGUF", 4) != 0) {
        wprint(L"[错误] 文件头不是 GGUF，无法配置: \"%ls\"\n", path);
        return FALSE;
    }
    version = (unsigned int)header[4] |
              ((unsigned int)header[5] << 8) |
              ((unsigned int)header[6] << 16) |
              ((unsigned int)header[7] << 24);
    if (version < 1u || version > 3u) {
        wprint(L"[错误] 不支持的 GGUF 版本: \"%ls\"\n", path);
        return FALSE;
    }
    return TRUE;
}

static void print_worker_hint(void)
{
    if (path_exists(g_worker) && !is_directory(g_worker)) {
        wprint(L"[信息] 本地推理组件已安装，重新启动 FinEdu 后即可使用。\n");
        return;
    }
    wprint(L"[提示] 尚未检测到本地推理组件 finedu-local.exe。\n");
    wprint(L"       模型已配置，但离线问答还需要先构建 CPU 推理组件:\n");
    wprint(L"         powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"%ls\\server-c\\build-local.ps1\"\n", g_root);
    wprint(L"       构建完成后重新运行 start_offline.cmd。\n");
}

static BOOL activate_staged(const WCHAR *staged)
{
    WCHAR backup[PATH_CAP];
    BOOL had_target = FALSE;

    if (fmtw(backup, PATH_CAP, L"%ls.bak", g_target) < 0) return FALSE;
    if (path_exists(g_target)) {
        DWORD err;
        if (is_directory(g_target)) {
            wprint(L"[错误] 模型目标路径是目录，无法替换: \"%ls\"。\n", g_target);
            return FALSE;
        }
        if (path_exists(backup)) {
            if (is_directory(backup) || !DeleteFileW(backup)) {
                err = GetLastError();
                wprint(L"[错误] 无法移除旧备份 \"%ls\"（错误 %lu），请关闭占用它的程序。\n",
                       backup, (unsigned long)err);
                return FALSE;
            }
        }
        if (!MoveFileExW(g_target, backup, MOVEFILE_REPLACE_EXISTING)) {
            err = GetLastError();
            wprint(L"[错误] 无法备份当前模型，未做任何替换（错误 %lu）。\n", (unsigned long)err);
            return FALSE;
        }
        had_target = TRUE;
    }
    if (!MoveFileExW(staged, g_target, MOVEFILE_REPLACE_EXISTING)) {
        DWORD err = GetLastError();
        if (had_target) {
            MoveFileExW(backup, g_target, MOVEFILE_REPLACE_EXISTING);
        }
        wprint(L"[错误] 无法替换模型文件，请先停止正在运行的 FinEdu（错误 %lu）。\n", (unsigned long)err);
        return FALSE;
    }
    return TRUE;
}

static BOOL configure_local(const WCHAR *source)
{
    WCHAR full[PATH_CAP];
    WCHAR staged[PATH_CAP];
    DWORD n;

    if (!validate_gguf_file(source)) return FALSE;
    n = GetFullPathNameW(source, PATH_CAP, full, NULL);
    if (n == 0 || n >= PATH_CAP) {
        wprint(L"[错误] 无法解析模型路径: \"%ls\"。\n", source);
        return FALSE;
    }
    if (_wcsicmp(full, g_target) == 0) {
        wprint(L"[信息] 该文件已经是当前使用的模型: \"%ls\"\n", g_target);
        print_worker_hint();
        return TRUE;
    }
    if (path_exists(g_target)) {
        if (is_directory(g_target)) {
            wprint(L"[错误] 模型目标路径是目录，无法替换: \"%ls\"。\n", g_target);
            return FALSE;
        }
        wprint(L"[提示] 配置后将替换当前模型 \"%ls\"。\n", g_target);
        wprint(L"       原模型会保留为 \"model.gguf.bak\"。\n");
        if (!prompt_yes_no(L"是否继续? [Y/N]: ")) {
            wprint(L"已取消。\n");
            return FALSE;
        }
    }
    if (!ensure_local_dirs()) return FALSE;
    if (fmtw(staged, PATH_CAP, L"%ls.installing", g_target) < 0) return FALSE;
    if (path_exists(staged)) {
        if (is_directory(staged) || !DeleteFileW(staged)) {
            wprint(L"[错误] 无法移除残留临时文件 \"%ls\"。\n", staged);
            return FALSE;
        }
    }
    wprint(L"[信息] 正在复制模型，请稍候...\n");
    if (!CopyFileW(full, staged, FALSE)) {
        DWORD err = GetLastError();
        DeleteFileW(staged);
        wprint(L"[错误] 复制模型失败，请检查磁盘空间和文件读取权限（错误 %lu）。\n", (unsigned long)err);
        return FALSE;
    }
    if (!activate_staged(staged)) return FALSE;
    wprint(L"[成功] 已配置 GGUF 模型: \"%ls\"\n", full);
    wprint(L"       当前模型位置: \"%ls\"\n", g_target);
    print_worker_hint();
    return TRUE;
}

typedef struct {
    BOOL secure;
    WCHAR host[512];
    INTERNET_PORT port;
    WCHAR path[8192];
} URL_PARTS;

typedef struct {
    HINTERNET session;
    HINTERNET connect;
    HINTERNET request;
} HTTP_REQ;

static void http_req_close(HTTP_REQ *req)
{
    if (req->request) WinHttpCloseHandle(req->request);
    if (req->connect) WinHttpCloseHandle(req->connect);
    if (req->session) WinHttpCloseHandle(req->session);
    ZeroMemory(req, sizeof(*req));
}

static BOOL parse_url(const WCHAR *url, URL_PARTS *parts)
{
    URL_COMPONENTS uc;
    WCHAR path_buffer[4096];
    WCHAR extra_buffer[2048];

    ZeroMemory(parts, sizeof(*parts));
    ZeroMemory(&uc, sizeof(uc));
    ZeroMemory(path_buffer, sizeof(path_buffer));
    ZeroMemory(extra_buffer, sizeof(extra_buffer));
    uc.dwStructSize = sizeof(uc);
    uc.lpszHostName = parts->host;
    uc.dwHostNameLength = (DWORD)ARRAYSIZE(parts->host);
    uc.lpszUrlPath = path_buffer;
    uc.dwUrlPathLength = (DWORD)ARRAYSIZE(path_buffer);
    uc.lpszExtraInfo = extra_buffer;
    uc.dwExtraInfoLength = (DWORD)ARRAYSIZE(extra_buffer);

    if (!WinHttpCrackUrl(url, 0, 0, &uc)) return FALSE;
    if (uc.nScheme != INTERNET_SCHEME_HTTPS && uc.nScheme != INTERNET_SCHEME_HTTP) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return FALSE;
    }
    parts->secure = (uc.nScheme == INTERNET_SCHEME_HTTPS);
    parts->port = uc.nPort;
    if (fmtw(parts->path, ARRAYSIZE(parts->path), L"%ls%ls", path_buffer, extra_buffer) < 0) {
        SetLastError(ERROR_INSUFFICIENT_BUFFER);
        return FALSE;
    }
    return TRUE;
}

static BOOL is_local_host(const WCHAR *host)
{
    return _wcsicmp(host, L"localhost") == 0 ||
           wcscmp(host, L"127.0.0.1") == 0 ||
           wcscmp(host, L"::1") == 0;
}

static BOOL http_req_open(HTTP_REQ *req, const URL_PARTS *parts, const WCHAR *range_header)
{
    DWORD policy = WINHTTP_OPTION_REDIRECT_POLICY_ALWAYS;
    DWORD access = is_local_host(parts->host) ? WINHTTP_ACCESS_TYPE_NO_PROXY
                                               : WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY;
    DWORD flags = (parts->secure ? WINHTTP_FLAG_SECURE : 0) | WINHTTP_FLAG_REFRESH;

    ZeroMemory(req, sizeof(*req));
    req->session = WinHttpOpen(USER_AGENT, access, WINHTTP_NO_PROXY_NAME,
                               WINHTTP_NO_PROXY_BYPASS, 0);
    if (!req->session) goto fail;
    if (!WinHttpSetTimeouts(req->session, HTTP_TIMEOUT_MS, HTTP_TIMEOUT_MS,
                            HTTP_TIMEOUT_MS, HTTP_TIMEOUT_MS)) goto fail;
    if (!WinHttpSetOption(req->session, WINHTTP_OPTION_REDIRECT_POLICY, &policy, sizeof(policy))) {
        /* Some Windows versions only accept the redirect policy on the request handle. */
        SetLastError(ERROR_SUCCESS);
    }
    req->connect = WinHttpConnect(req->session, parts->host, parts->port, 0);
    if (!req->connect) goto fail;
    req->request = WinHttpOpenRequest(req->connect, L"GET", parts->path, NULL,
                                      WINHTTP_NO_REFERER, NULL, flags);
    if (!req->request) goto fail;
    if (!WinHttpSetOption(req->request, WINHTTP_OPTION_REDIRECT_POLICY, &policy, sizeof(policy))) {
        if (GetLastError() == ERROR_WINHTTP_INCORRECT_HANDLE_TYPE) {
            SetLastError(ERROR_SUCCESS);
        } else {
            goto fail;
        }
    }
    if (!WinHttpAddRequestHeaders(req->request, L"Accept-Encoding: identity\r\n", (DWORD)-1L,
                                  WINHTTP_ADDREQ_FLAG_ADD | WINHTTP_ADDREQ_FLAG_REPLACE)) goto fail;
    if (range_header && range_header[0]) {
        if (!WinHttpAddRequestHeaders(req->request, range_header, (DWORD)-1L,
                                      WINHTTP_ADDREQ_FLAG_ADD | WINHTTP_ADDREQ_FLAG_REPLACE)) goto fail;
    }
    if (!WinHttpSendRequest(req->request, WINHTTP_NO_ADDITIONAL_HEADERS, 0,
                            WINHTTP_NO_REQUEST_DATA, 0, 0, 0)) goto fail;
    if (!WinHttpReceiveResponse(req->request, NULL)) goto fail;
    return TRUE;

fail:
    {
        DWORD err = GetLastError();
        http_req_close(req);
        SetLastError(err);
    }
    return FALSE;
}

static BOOL get_http_status(HINTERNET request, DWORD *status)
{
    DWORD size = sizeof(*status);
    return WinHttpQueryHeaders(request,
                               WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                               WINHTTP_HEADER_NAME_BY_INDEX, status, &size,
                               WINHTTP_NO_HEADER_INDEX);
}

static BOOL http_probe(const WCHAR *url, DWORD *status_out, DWORD *error_out)
{
    URL_PARTS parts;
    HTTP_REQ req;
    DWORD status = 0;

    *status_out = 0;
    *error_out = 0;
    ZeroMemory(&req, sizeof(req));
    if (!parse_url(url, &parts)) {
        *error_out = GetLastError();
        if (*error_out == 0) *error_out = ERROR_INVALID_PARAMETER;
        return FALSE;
    }
    if (!http_req_open(&req, &parts, L"Range: bytes=0-0\r\n")) {
        *error_out = GetLastError();
        http_req_close(&req);
        return FALSE;
    }
    if (!get_http_status(req.request, &status)) {
        *error_out = GetLastError();
        http_req_close(&req);
        return FALSE;
    }
    http_req_close(&req);
    *status_out = status;
    return status >= 200 && status < 300;
}

static BOOL check_mirror(void)
{
    DWORD status = 0;
    DWORD err = 0;

    wprint(L"[信息] 正在检测模型下载源: \"%ls\"\n", g_endpoint);
    if (!endpoint_scheme_ok()) {
        wprint(L"[错误] HF_ENDPOINT 必须以 https:// 或 http:// 开头: \"%ls\"\n", g_endpoint);
        return FALSE;
    }
    if (http_probe(g_qwen_url, &status, &err)) {
        wprint(L"[成功] 下载源可达: \"%ls\"\n", g_endpoint);
        return TRUE;
    }
    wprint(L"[错误] 无法访问模型下载源: \"%ls\"\n", g_endpoint);
    if (status != 0) {
        wprint(L"       HTTP 状态码: %lu\n", (unsigned long)status);
    } else if (err != 0) {
        wprint(L"       WinHTTP 错误码: %lu\n", (unsigned long)err);
    }
    wprint(L"       请检查网络、代理或 HF_ENDPOINT 配置后重试。\n");
    wprint(L"       可切换下载源，例如在当前窗口执行:\n");
    wprint(L"         set HF_ENDPOINT=https://hf-mirror.com\n");
    wprint(L"         set HF_ENDPOINT=https://huggingface.co\n");
    return FALSE;
}

static int download_attempt(const WCHAR *url, const WCHAR *part, BOOL *fatal_out)
{
    URL_PARTS parts;
    HTTP_REQ req;
    DWORD status = 0;
    DWORD error = 0;
    DWORD avail = 0;
    DWORD got = 0;
    HANDLE file = INVALID_HANDLE_VALUE;
    BYTE *buffer = NULL;
    WCHAR range[64];
    uint64_t offset = 0;
    uint64_t current = 0;
    uint64_t last_report = 0;
    DWORD last_tick = 0;
    BOOL append = FALSE;
    int result = 1;

    *fatal_out = FALSE;
    ZeroMemory(&req, sizeof(req));
    ZeroMemory(range, sizeof(range));
    if (!get_file_size(part, &offset)) offset = 0;
    if (offset >= QWEN_SIZE) return 0;

    if (offset > 0) {
        fmtw(range, ARRAYSIZE(range), L"Range: bytes=%llu-\r\n", (unsigned long long)offset);
    }
    if (!parse_url(url, &parts)) {
        error = GetLastError();
        wprint(L"[错误] 模型下载地址无效（错误 %lu）。\n", (unsigned long)error);
        *fatal_out = TRUE;
        return 1;
    }
    if (!http_req_open(&req, &parts, range)) {
        error = GetLastError();
        wprint(L"[提示] 连接下载源失败（WinHTTP 错误 %lu）。\n", (unsigned long)error);
        goto cleanup;
    }
    if (!get_http_status(req.request, &status)) {
        error = GetLastError();
        wprint(L"[提示] 无法读取下载响应状态（WinHTTP 错误 %lu）。\n", (unsigned long)error);
        goto cleanup;
    }
    if (status == 206) {
        append = offset > 0;
    } else if (status == 200) {
        append = FALSE;
        if (offset > 0) {
            wprint(L"[提示] 服务器未支持断点续传，将从零开始下载。\n");
        }
    } else if (status == 416) {
        wprint(L"[错误] 服务器拒绝断点续传（HTTP 416），请删除临时文件后重试。\n");
        *fatal_out = TRUE;
        goto cleanup;
    } else {
        wprint(L"[错误] 下载请求返回 HTTP %lu。\n", (unsigned long)status);
        *fatal_out = (status < 500 && status != 408 && status != 429);
        goto cleanup;
    }

    if (append) {
        LARGE_INTEGER position;
        file = CreateFileW(part, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ,
                           NULL, OPEN_EXISTING,
                           FILE_ATTRIBUTE_NORMAL | FILE_FLAG_SEQUENTIAL_SCAN, NULL);
        if (file == INVALID_HANDLE_VALUE) {
            error = GetLastError();
            wprint(L"[错误] 无法打开临时文件继续下载（错误 %lu）。\n", (unsigned long)error);
            *fatal_out = TRUE;
            goto cleanup;
        }
        position.QuadPart = (LONGLONG)offset;
        if (!SetFilePointerEx(file, position, NULL, FILE_BEGIN) || !SetEndOfFile(file)) {
            error = GetLastError();
            wprint(L"[错误] 无法定位临时文件写入位置（错误 %lu）。\n", (unsigned long)error);
            *fatal_out = TRUE;
            goto cleanup;
        }
    } else {
        file = CreateFileW(part, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ,
                           NULL, CREATE_ALWAYS,
                           FILE_ATTRIBUTE_NORMAL | FILE_FLAG_SEQUENTIAL_SCAN, NULL);
        if (file == INVALID_HANDLE_VALUE) {
            error = GetLastError();
            wprint(L"[错误] 无法创建临时文件（错误 %lu）。\n", (unsigned long)error);
            *fatal_out = TRUE;
            goto cleanup;
        }
        offset = 0;
    }

    buffer = (BYTE *)malloc(DOWNLOAD_CHUNK);
    if (!buffer) {
        wprint(L"[错误] 内存不足，无法分配下载缓冲区。\n");
        *fatal_out = TRUE;
        goto cleanup;
    }
    current = offset;
    last_report = offset;
    last_tick = GetTickCount();

    for (;;) {
        if (!WinHttpQueryDataAvailable(req.request, &avail)) {
            error = GetLastError();
            wprint(L"[提示] 下载连接中断（WinHTTP 错误 %lu）。\n", (unsigned long)error);
            goto cleanup;
        }
        if (avail == 0) break;
        while (avail > 0) {
            DWORD want = avail > DOWNLOAD_CHUNK ? DOWNLOAD_CHUNK : avail;
            DWORD written = 0;
            got = 0;
            if (!WinHttpReadData(req.request, buffer, want, &got)) {
                error = GetLastError();
                wprint(L"[提示] 读取下载数据失败（WinHTTP 错误 %lu）。\n", (unsigned long)error);
                goto cleanup;
            }
            if (got == 0) {
                avail = 0;
                break;
            }
            if (!WriteFile(file, buffer, got, &written, NULL) || written != got) {
                error = GetLastError();
                wprint(L"[错误] 写入模型文件失败（错误 %lu），请检查磁盘空间。\n", (unsigned long)error);
                *fatal_out = TRUE;
                goto cleanup;
            }
            current += got;
            avail -= got;
            if (current > QWEN_SIZE) {
                wprint(L"[错误] 下载内容超过预期大小。\n");
                *fatal_out = TRUE;
                goto cleanup;
            }
            if (current == QWEN_SIZE ||
                current - last_report >= 64u * 1024u * 1024u ||
                GetTickCount() - last_tick >= 1000u) {
                double percent = 100.0 * (double)current / (double)QWEN_SIZE;
                wprint(L"[信息] 下载进度: %.1f%% (%llu / %llu 字节)\n", percent,
                       (unsigned long long)current, (unsigned long long)QWEN_SIZE);
                last_report = current;
                last_tick = GetTickCount();
            }
        }
    }

    FlushFileBuffers(file);
    if (current == QWEN_SIZE) {
        result = 0;
    } else {
        wprint(L"[提示] 下载连接提前结束，已下载 %llu / %llu 字节。\n",
               (unsigned long long)current, (unsigned long long)QWEN_SIZE);
    }

cleanup:
    if (buffer) free(buffer);
    if (file != INVALID_HANDLE_VALUE) CloseHandle(file);
    http_req_close(&req);
    return result;
}

static BOOL qwen_download(const WCHAR *url, const WCHAR *part)
{
    int attempt;
    for (attempt = 1; attempt <= 5; attempt++) {
        uint64_t part_size = 0;
        BOOL fatal = FALSE;
        BOOL have_part = get_file_size(part, &part_size);
        if (have_part && part_size == QWEN_SIZE) return TRUE;
        if (have_part && part_size > QWEN_SIZE) {
            wprint(L"[提示] 临时文件大小异常，将重新下载。\n");
            DeleteFileW(part);
            part_size = 0;
        }
        if (part_size > 0) {
            wprint(L"[信息] 发现未完成的下载，将从断点继续。\n");
        }
        wprint(L"[信息] 正在下载 Qwen3-1.7B Q4_K_M GGUF，约 %llu 字节...\n",
               (unsigned long long)QWEN_SIZE);
        wprint(L"       下载地址: \"%ls\"\n", url);
        if (download_attempt(url, part, &fatal) == 0) return TRUE;
        if (fatal) return FALSE;
        if (attempt < 5) {
            wprint(L"[提示] 下载中断，3 秒后重试 (%d/5)...\n", attempt);
            Sleep(3000);
        }
    }
    return FALSE;
}

static BOOL install_qwen(void)
{
    WCHAR part[PATH_CAP];
    WCHAR hash[65];
    uint64_t target_size = 0;
    uint64_t part_size = 0;

    if (get_file_size(g_target, &target_size) && target_size == QWEN_SIZE) {
        if (sha256_file(g_target, hash) && _wcsicmp(hash, QWEN_SHA256) == 0) {
            wprint(L"[信息] 当前已安装相同的 Qwen3-1.7B Q4_K_M GGUF。\n");
            print_worker_hint();
            return TRUE;
        }
    }
    if (!check_mirror()) return FALSE;
    if (path_exists(g_target)) {
        if (is_directory(g_target)) {
            wprint(L"[错误] 模型目标路径是目录，无法替换: \"%ls\"。\n", g_target);
            return FALSE;
        }
        wprint(L"[提示] 即将下载并替换当前模型 \"%ls\"。\n", g_target);
        wprint(L"       原模型会保留为 \"model.gguf.bak\"。\n");
        if (!prompt_yes_no(L"是否继续? [Y/N]: ")) {
            wprint(L"已取消。\n");
            return FALSE;
        }
    }
    if (!ensure_local_dirs()) return FALSE;
    if (fmtw(part, PATH_CAP, L"%ls.part", g_target) < 0) return FALSE;
    if (!qwen_download(g_qwen_url, part)) {
        wprint(L"[错误] 模型下载失败。已下载的部分会保留，重新运行可续传。\n");
        return FALSE;
    }
    wprint(L"[信息] 正在校验 SHA256...\n");
    if (!get_file_size(part, &part_size) || part_size != QWEN_SIZE) {
        wprint(L"[错误] 下载文件大小不匹配。\n");
        return FALSE;
    }
    if (!sha256_file(part, hash)) {
        wprint(L"[错误] 无法计算下载文件的 SHA256。\n");
        return FALSE;
    }
    if (_wcsicmp(hash, QWEN_SHA256) != 0) {
        wprint(L"[错误] SHA256 校验失败，文件可能损坏或来源不匹配。\n");
        wprint(L"       已删除临时文件，请重新运行本程序下载。\n");
        DeleteFileW(part);
        return FALSE;
    }
    if (!activate_staged(part)) return FALSE;
    wprint(L"[成功] 已安装并配置 Qwen3-1.7B Q4_K_M GGUF。\n");
    wprint(L"       当前模型位置: \"%ls\"\n", g_target);
    print_worker_hint();
    return TRUE;
}

static void show_status(void)
{
    uint64_t size = 0;
    WIN32_FILE_ATTRIBUTE_DATA data;
    WCHAR hash[65];

    wprint(L"\n仓库目录: \"%ls\\\"\n", g_root);
    wprint(L"模型目标: \"%ls\"\n", g_target);
    wprint(L"当前下载源: \"%ls\"\n", g_endpoint);
    if (!path_exists(g_target)) {
        wprint(L"模型状态: 未配置\n");
    } else if (is_directory(g_target)) {
        wprint(L"模型状态: 目标路径是目录\n");
    } else if (get_file_size(g_target, &size)) {
        if (GetFileAttributesExW(g_target, GetFileExInfoStandard, &data)) {
            FILETIME local_time;
            SYSTEMTIME sys_time;
            FileTimeToLocalFileTime(&data.ftLastWriteTime, &local_time);
            FileTimeToSystemTime(&local_time, &sys_time);
            wprint(L"模型状态: 已配置，大小 %llu 字节，修改时间 %04u-%02u-%02u %02u:%02u:%02u\n",
                   (unsigned long long)size,
                   (unsigned int)sys_time.wYear, (unsigned int)sys_time.wMonth,
                   (unsigned int)sys_time.wDay, (unsigned int)sys_time.wHour,
                   (unsigned int)sys_time.wMinute, (unsigned int)sys_time.wSecond);
        } else {
            wprint(L"模型状态: 已配置，大小 %llu 字节\n", (unsigned long long)size);
        }
        if (sha256_file(g_target, hash)) {
            wprint(L"SHA256: %ls\n", hash);
        }
        {
            WCHAR backup[PATH_CAP];
            if (fmtw(backup, PATH_CAP, L"%ls.bak", g_target) >= 0 && path_exists(backup)) {
                wprint(L"旧模型备份: \"%ls\"\n", backup);
            }
        }
    } else {
        wprint(L"模型状态: 已配置\n");
    }
    wprint(L"CPU 推理组件: %ls\n",
           (path_exists(g_worker) && !is_directory(g_worker)) ? L"已安装" : L"未安装");
    if (path_exists(g_local_dir)) {
        WCHAR gpu[PATH_CAP];
        if (fmtw(gpu, PATH_CAP, L"%ls\\finedu-vulkan.exe", g_local_dir) >= 0 &&
            path_exists(gpu) && !is_directory(gpu)) {
            wprint(L"Vulkan 推理组件: 已安装\n");
        }
        if (fmtw(gpu, PATH_CAP, L"%ls\\finedu-cuda.exe", g_local_dir) >= 0 &&
            path_exists(gpu) && !is_directory(gpu)) {
            wprint(L"CUDA 推理组件: 已安装\n");
        }
    }
    print_worker_hint();
}

static void print_help(void)
{
    wprint(L"用法:\n");
    wprint(L"  llm_setup                                 打开交互菜单\n");
    wprint(L"  llm_setup \"X:\\path\\model.gguf\"            配置已有 GGUF 模型\n");
    wprint(L"  llm_setup --model \"X:\\path\\model.gguf\"    配置已有 GGUF 模型\n");
    wprint(L"  llm_setup --qwen                          下载并安装 Qwen3-1.7B Q4_K_M\n");
    wprint(L"  llm_setup --check-mirror                  检测模型下载源是否可达\n");
    wprint(L"  llm_setup --status                        查看当前模型和推理组件\n");
    wprint(L"  llm_setup --help                          显示此帮助\n");
    wprint(L"\n说明:\n");
    wprint(L"  - 配置会把模型复制为 server-c\\build\\local\\model.gguf。\n");
    wprint(L"  - 替换旧模型时，旧文件保留为 model.gguf.bak。\n");
    wprint(L"  - Qwen3 来自 ggml-org/Qwen3-1.7B-GGUF 的 Q4_K_M 量化，固定提交并校验 SHA256。\n");
    wprint(L"  - 下载约 1.2 GiB，模型许可为 Apache-2.0。\n");
    wprint(L"  - 默认从 hf-mirror.com 镜像下载；可先设置 HF_ENDPOINT 覆盖，例如 https://huggingface.co。\n");
    wprint(L"  - 首次使用本地问答前，还需要按 docs\\offline-auth.md 构建 finedu-local.exe。\n");
}

static void print_menu(void)
{
    wprint(L"\n");
    wprint(L"==================================================\n");
    wprint(L"  FinEdu GGUF 模型配置\n");
    wprint(L"==================================================\n");
    wprint(L"  [1] 配置已有 GGUF 模型文件\n");
    wprint(L"  [2] 安装 Qwen3-1.7B Q4_K_M GGUF    约 1.2 GiB\n");
    wprint(L"  [3] 查看当前配置和推理组件状态\n");
    wprint(L"  [4] 检测下载镜像可达性\n");
    wprint(L"  [5] 退出\n");
    wprint(L"\n");
}

static int run_menu(void)
{
    WCHAR line[PATH_CAP];
    for (;;) {
        print_menu();
        wprint(L"请选择 [1-5]: ");
        if (!read_line_w(line, ARRAYSIZE(line))) break;
        if (line[0] == L'\0') continue;
        if (line[0] == L'5') break;
        if (line[0] == L'1') {
            wprint(L"请输入或拖入 GGUF 文件完整路径: ");
            if (!read_line_w(line, ARRAYSIZE(line))) break;
            unquote_w(line);
            if (line[0] != L'\0') {
                (void)configure_local(line);
                wait_enter();
            }
        } else if (line[0] == L'2') {
            (void)install_qwen();
            wait_enter();
        } else if (line[0] == L'3') {
            show_status();
            wait_enter();
        } else if (line[0] == L'4') {
            (void)check_mirror();
            wait_enter();
        }
    }
    return 0;
}

static int run_cli(int argc, WCHAR **argv)
{
    const WCHAR *option = argv[1];
    if (_wcsicmp(option, L"--help") == 0 || _wcsicmp(option, L"-h") == 0) {
        print_help();
        return 0;
    }
    if (_wcsicmp(option, L"--status") == 0) {
        show_status();
        return 0;
    }
    if (_wcsicmp(option, L"--qwen") == 0) {
        return install_qwen() ? 0 : 1;
    }
    if (_wcsicmp(option, L"--check-mirror") == 0) {
        return check_mirror() ? 0 : 1;
    }
    if (_wcsicmp(option, L"--model") == 0) {
        if (argc < 3 || argv[2][0] == L'\0') {
            wprint(L"[错误] --model 需要一个 GGUF 文件路径。\n");
            return 2;
        }
        return configure_local(argv[2]) ? 0 : 1;
    }
    if (option[0] == L'-') {
        wprint(L"[错误] 未知参数: %ls\n", option);
        wprint(L"运行 llm_setup --help 查看用法。\n");
        return 2;
    }
    return configure_local(option) ? 0 : 1;
}

int wmain(int argc, WCHAR **argv)
{
    int rc;
    g_original_output_cp = GetConsoleOutputCP();
    g_original_input_cp = GetConsoleCP();
    SetConsoleOutputCP(CP_UTF8);
    SetConsoleCP(CP_UTF8);
    SetConsoleTitleW(L"FinEdu GGUF 模型配置");

    if (!setup_paths() || !init_settings()) {
        rc = 1;
        goto finish;
    }
    if (argc <= 1) {
        rc = run_menu();
    } else {
        rc = run_cli(argc, argv);
    }

finish:
    if (g_original_output_cp != 0) SetConsoleOutputCP(g_original_output_cp);
    if (g_original_input_cp != 0) SetConsoleCP(g_original_input_cp);
    return rc;
}
