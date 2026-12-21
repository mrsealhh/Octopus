/*
 * octopus-signal — tiny zero-dependency native C forwarder and loopback MCP stdio bridge.
 *
 * Replaces a 2.4-4.7 MB .NET NativeAOT executable with a ~40 KB native binary that starts in <1 ms
 * and uses negligible RAM. Matches the C# SignalForwarder behavior 1:1 on macOS, Linux,
 * and Windows.
 */

#if !defined(_WIN32)
#define _POSIX_C_SOURCE 200809L
#define _DARWIN_C_SOURCE 1
#endif

#include <ctype.h>
#include <errno.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#if defined(_WIN32)
#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
#include <direct.h>
#include <io.h>
#include <fcntl.h>
#pragma comment(lib, "ws2_32.lib")
typedef SOCKET os_socket_t;
#define OS_INVALID_SOCKET INVALID_SOCKET
#else
#include <arpa/inet.h>
#include <fcntl.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#include <poll.h>
#include <pwd.h>
#include <signal.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/time.h>
#include <sys/types.h>
#include <sys/un.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>
typedef int os_socket_t;
#define OS_INVALID_SOCKET (-1)
#endif

#define ENVELOPE_VERSION 1
#define MAX_PAYLOAD_BYTES (8 * 1024 * 1024)
#define MAX_MCP_BYTES (4 * 1024 * 1024)
#define STDIN_READ_TIMEOUT_MS 2000
#define IPC_SEND_TIMEOUT_MS 150
#define CHAIN_TIMEOUT_MS 10000
#define MCP_REQUEST_TIMEOUT_MS 120000
#define REPEAT_WINDOW_MS 2000

/* ========================================================================== */
/* Growable byte buffer                                                       */
/* ========================================================================== */

typedef struct {
    char *data;
    size_t len;
    size_t cap;
} Buf;

static void buf_init(Buf *b) {
    b->data = NULL;
    b->len = 0;
    b->cap = 0;
}

static void buf_free(Buf *b) {
    free(b->data);
    b->data = NULL;
    b->len = 0;
    b->cap = 0;
}

static int buf_reserve(Buf *b, size_t extra) {
    if (extra > SIZE_MAX - b->len - 1) return 0;
    size_t need = b->len + extra + 1;
    if (need <= b->cap) return 1;
    size_t ncap = b->cap ? b->cap : 256;
    while (ncap < need) {
        if (ncap > SIZE_MAX / 2) {
            ncap = need;
            break;
        }
        ncap *= 2;
    }
    char *p = (char *)realloc(b->data, ncap);
    if (!p) return 0;
    b->data = p;
    b->cap = ncap;
    return 1;
}

static int buf_append(Buf *b, const char *s, size_t n) {
    if (!buf_reserve(b, n)) return 0;
    if (n > 0) memcpy(b->data + b->len, s, n);
    b->len += n;
    b->data[b->len] = '\0';
    return 1;
}

static int buf_append_str(Buf *b, const char *s) {
    return buf_append(b, s, s ? strlen(s) : 0);
}

static int buf_append_ch(Buf *b, char c) {
    return buf_append(b, &c, 1);
}

static int buf_append_i64(Buf *b, int64_t v) {
    char tmp[32];
    int n = snprintf(tmp, sizeof(tmp), "%lld", (long long)v);
    if (n <= 0) return 0;
    return buf_append(b, tmp, (size_t)n);
}

static int ascii_strcasecmp(const char *a, const char *b) {
    while (*a && *b) {
        int ca = tolower((unsigned char)*a++);
        int cb = tolower((unsigned char)*b++);
        if (ca != cb) return ca - cb;
    }
    return tolower((unsigned char)*a) - tolower((unsigned char)*b);
}

static int ascii_strncasecmp(const char *a, const char *b, size_t n) {
    for (size_t i = 0; i < n; i++) {
        int ca = tolower((unsigned char)a[i]);
        int cb = tolower((unsigned char)b[i]);
        if (ca != cb || ca == 0) return ca - cb;
    }
    return 0;
}

static int is_blank(const char *s) {
    if (!s) return 1;
    while (*s) {
        if (!isspace((unsigned char)*s)) return 0;
        s++;
    }
    return 1;
}

static int64_t now_unix_ms(void) {
#if defined(_WIN32)
    FILETIME ft;
    GetSystemTimeAsFileTime(&ft);
    ULARGE_INTEGER uli;
    uli.LowPart = ft.dwLowDateTime;
    uli.HighPart = ft.dwHighDateTime;
    return (int64_t)((uli.QuadPart - 116444736000000000ULL) / 10000ULL);
#else
    struct timeval tv;
    gettimeofday(&tv, NULL);
    return (int64_t)tv.tv_sec * 1000 + (int64_t)(tv.tv_usec / 1000);
#endif
}

static int64_t now_mono_ms(void) {
#if defined(_WIN32)
    return (int64_t)GetTickCount64();
#else
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (int64_t)ts.tv_sec * 1000 + (int64_t)(ts.tv_nsec / 1000000);
#endif
}

static const char *os_getenv(const char *name) {
    return getenv(name);
}

/* ========================================================================== */
/* Minimal JSON escaping & parsing helpers                                    */
/* ========================================================================== */

static int buf_append_json_string(Buf *b, const char *s, size_t len) {
    if (!buf_append_ch(b, '"')) return 0;
    for (size_t i = 0; i < len; i++) {
        unsigned char c = (unsigned char)s[i];
        switch (c) {
            case '"':  if (!buf_append(b, "\\\"", 2)) return 0; break;
            case '\\': if (!buf_append(b, "\\\\", 2)) return 0; break;
            case '\b': if (!buf_append(b, "\\b", 2)) return 0; break;
            case '\f': if (!buf_append(b, "\\f", 2)) return 0; break;
            case '\n': if (!buf_append(b, "\\n", 2)) return 0; break;
            case '\r': if (!buf_append(b, "\\r", 2)) return 0; break;
            case '\t': if (!buf_append(b, "\\t", 2)) return 0; break;
            default:
                if (c < 0x20) {
                    char esc[7];
                    snprintf(esc, sizeof(esc), "\\u%04x", (unsigned)c);
                    if (!buf_append(b, esc, 6)) return 0;
                } else {
                    if (!buf_append_ch(b, (char)c)) return 0;
                }
                break;
        }
    }
    return buf_append_ch(b, '"');
}

static int buf_append_json_cstr(Buf *b, const char *s) {
    return buf_append_json_string(b, s ? s : "", s ? strlen(s) : 0);
}

static void skip_ws(const char *s, size_t len, size_t *pos) {
    while (*pos < len && (s[*pos] == ' ' || s[*pos] == '\t' || s[*pos] == '\r' || s[*pos] == '\n')) {
        (*pos)++;
    }
}

static int hex_val(char c) {
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'a' && c <= 'f') return c - 'a' + 10;
    if (c >= 'A' && c <= 'F') return c - 'A' + 10;
    return -1;
}

static int buf_append_utf8_cp(Buf *b, uint32_t cp) {
    char tmp[4];
    if (cp <= 0x7F) {
        tmp[0] = (char)cp;
        return buf_append(b, tmp, 1);
    } else if (cp <= 0x7FF) {
        tmp[0] = (char)(0xC0 | (cp >> 6));
        tmp[1] = (char)(0x80 | (cp & 0x3F));
        return buf_append(b, tmp, 2);
    } else if (cp <= 0xFFFF) {
        tmp[0] = (char)(0xE0 | (cp >> 12));
        tmp[1] = (char)(0x80 | ((cp >> 6) & 0x3F));
        tmp[2] = (char)(0x80 | (cp & 0x3F));
        return buf_append(b, tmp, 3);
    } else if (cp <= 0x10FFFF) {
        tmp[0] = (char)(0xF0 | (cp >> 18));
        tmp[1] = (char)(0x80 | ((cp >> 12) & 0x3F));
        tmp[2] = (char)(0x80 | ((cp >> 6) & 0x3F));
        tmp[3] = (char)(0x80 | (cp & 0x3F));
        return buf_append(b, tmp, 4);
    }
    return 0;
}

/* Parse JSON string starting at s[*pos] == '"'. If out != NULL, appends decoded UTF-8 into out. */
static int json_parse_string(const char *s, size_t len, size_t *pos, Buf *out) {
    if (*pos >= len || s[*pos] != '"') return 0;
    (*pos)++;
    while (*pos < len) {
        unsigned char c = (unsigned char)s[(*pos)++];
        if (c == '"') return 1;
        if (c < 0x20) return 0;
        if (c == '\\') {
            if (*pos >= len) return 0;
            char e = s[(*pos)++];
            switch (e) {
                case '"':  if (out && !buf_append_ch(out, '"')) return 0; break;
                case '\\': if (out && !buf_append_ch(out, '\\')) return 0; break;
                case '/':  if (out && !buf_append_ch(out, '/')) return 0; break;
                case 'b':  if (out && !buf_append_ch(out, '\b')) return 0; break;
                case 'f':  if (out && !buf_append_ch(out, '\f')) return 0; break;
                case 'n':  if (out && !buf_append_ch(out, '\n')) return 0; break;
                case 'r':  if (out && !buf_append_ch(out, '\r')) return 0; break;
                case 't':  if (out && !buf_append_ch(out, '\t')) return 0; break;
                case 'u': {
                    if (*pos + 4 > len) return 0;
                    uint32_t cp = 0;
                    for (int k = 0; k < 4; k++) {
                        int hv = hex_val(s[(*pos)++]);
                        if (hv < 0) return 0;
                        cp = (cp << 4) | (uint32_t)hv;
                    }
                    if (cp >= 0xD800 && cp <= 0xDBFF && *pos + 6 <= len && s[*pos] == '\\' && s[*pos + 1] == 'u') {
                        uint32_t lo = 0;
                        int ok = 1;
                        for (int k = 0; k < 4; k++) {
                            int hv = hex_val(s[*pos + 2 + k]);
                            if (hv < 0) { ok = 0; break; }
                            lo = (lo << 4) | (uint32_t)hv;
                        }
                        if (ok && lo >= 0xDC00 && lo <= 0xDFFF) {
                            *pos += 6;
                            cp = 0x10000 + (((cp - 0xD800) << 10) | (lo - 0xDC00));
                        }
                    }
                    if (out && !buf_append_utf8_cp(out, cp)) return 0;
                    break;
                }
                default: return 0;
            }
        } else {
            if (out && !buf_append_ch(out, (char)c)) return 0;
        }
    }
    return 0;
}

static int json_skip_value(const char *s, size_t len, size_t *pos, int depth);

static int json_skip_object(const char *s, size_t len, size_t *pos, int depth) {
    if (depth > 64 || *pos >= len || s[*pos] != '{') return 0;
    (*pos)++;
    skip_ws(s, len, pos);
    if (*pos < len && s[*pos] == '}') { (*pos)++; return 1; }
    while (*pos < len) {
        skip_ws(s, len, pos);
        if (!json_parse_string(s, len, pos, NULL)) return 0;
        skip_ws(s, len, pos);
        if (*pos >= len || s[*pos] != ':') return 0;
        (*pos)++;
        if (!json_skip_value(s, len, pos, depth + 1)) return 0;
        skip_ws(s, len, pos);
        if (*pos >= len) return 0;
        if (s[*pos] == '}') { (*pos)++; return 1; }
        if (s[*pos] != ',') return 0;
        (*pos)++;
    }
    return 0;
}

static int json_skip_array(const char *s, size_t len, size_t *pos, int depth) {
    if (depth > 64 || *pos >= len || s[*pos] != '[') return 0;
    (*pos)++;
    skip_ws(s, len, pos);
    if (*pos < len && s[*pos] == ']') { (*pos)++; return 1; }
    while (*pos < len) {
        if (!json_skip_value(s, len, pos, depth + 1)) return 0;
        skip_ws(s, len, pos);
        if (*pos >= len) return 0;
        if (s[*pos] == ']') { (*pos)++; return 1; }
        if (s[*pos] != ',') return 0;
        (*pos)++;
    }
    return 0;
}

static int json_skip_value(const char *s, size_t len, size_t *pos, int depth) {
    skip_ws(s, len, pos);
    if (*pos >= len) return 0;
    char c = s[*pos];
    if (c == '"') return json_parse_string(s, len, pos, NULL);
    if (c == '{') return json_skip_object(s, len, pos, depth);
    if (c == '[') return json_skip_array(s, len, pos, depth);
    if (c == 't' && *pos + 4 <= len && memcmp(s + *pos, "true", 4) == 0) { *pos += 4; return 1; }
    if (c == 'f' && *pos + 5 <= len && memcmp(s + *pos, "false", 5) == 0) { *pos += 5; return 1; }
    if (c == 'n' && *pos + 4 <= len && memcmp(s + *pos, "null", 4) == 0) { *pos += 4; return 1; }
    if (c == '-' || (c >= '0' && c <= '9')) {
        if (c == '-') (*pos)++;
        if (*pos >= len || !isdigit((unsigned char)s[*pos])) return 0;
        while (*pos < len && isdigit((unsigned char)s[*pos])) (*pos)++;
        if (*pos < len && s[*pos] == '.') {
            (*pos)++;
            if (*pos >= len || !isdigit((unsigned char)s[*pos])) return 0;
            while (*pos < len && isdigit((unsigned char)s[*pos])) (*pos)++;
        }
        if (*pos < len && (s[*pos] == 'e' || s[*pos] == 'E')) {
            (*pos)++;
            if (*pos < len && (s[*pos] == '+' || s[*pos] == '-')) (*pos)++;
            if (*pos >= len || !isdigit((unsigned char)s[*pos])) return 0;
            while (*pos < len && isdigit((unsigned char)s[*pos])) (*pos)++;
        }
        return 1;
    }
    return 0;
}

/* Find a top-level property in a JSON object and return its raw value slice [vstart, vend). */
static int json_find_top_property(const char *s, size_t len, const char *prop_name, size_t *vstart, size_t *vend) {
    size_t pos = 0;
    skip_ws(s, len, &pos);
    if (pos >= len || s[pos] != '{') return 0;
    pos++;
    skip_ws(s, len, &pos);
    if (pos < len && s[pos] == '}') return 0;

    int found = 0;
    while (pos < len) {
        Buf key;
        buf_init(&key);
        skip_ws(s, len, &pos);
        if (!json_parse_string(s, len, &pos, &key)) { buf_free(&key); return 0; }
        skip_ws(s, len, &pos);
        if (pos >= len || s[pos] != ':') { buf_free(&key); return 0; }
        pos++;
        skip_ws(s, len, &pos);
        size_t vs = pos;
        if (!json_skip_value(s, len, &pos, 0)) { buf_free(&key); return 0; }
        size_t ve = pos;
        if (key.data && strcmp(key.data, prop_name) == 0) {
            *vstart = vs;
            *vend = ve;
            found = 1;
        }
        buf_free(&key);
        skip_ws(s, len, &pos);
        if (pos >= len) return 0;
        if (s[pos] == '}') {
            pos++;
            skip_ws(s, len, &pos);
            return found && pos == len;
        }
        if (s[pos] != ',') return 0;
        pos++;
    }
    return 0;
}

/* ========================================================================== */
/* 128-bit FNV-1a throttle (matches SignalThrottle.cs)                        */
/* ========================================================================== */

static void fnv1a_128_hex(const char *data, size_t len, char out_hex[33]) {
    uint64_t h1 = 14695981039346656037ULL;
    uint64_t h2 = 7809847782465536322ULL;
    for (size_t i = 0; i < len; i++) {
        unsigned char b = (unsigned char)data[i];
        h1 = (h1 ^ b) * 1099511628211ULL;
        h2 = (h2 ^ (unsigned char)(b ^ 0xA5)) * 1099511628211ULL;
    }
    h1 ^= (uint64_t)len * 0x9E3779B97F4A7C15ULL;
    h2 ^= (uint64_t)len * 0xBF58476D1CE4E5B9ULL;
    snprintf(out_hex, 33, "%016llX%016llX", (unsigned long long)h1, (unsigned long long)h2);
}

static void get_throttle_dir(Buf *dir) {
    const char *tmp = NULL;
    const char *user = NULL;
#if defined(_WIN32)
    char tbuf[MAX_PATH];
    DWORD tlen = GetTempPathA(MAX_PATH, tbuf);
    if (tlen > 0 && tlen < MAX_PATH) {
        if (tlen > 1 && (tbuf[tlen - 1] == '\\' || tbuf[tlen - 1] == '/')) tbuf[tlen - 1] = '\0';
        tmp = tbuf;
    } else {
        tmp = ".";
    }
    user = os_getenv("USERNAME");
    if (!user || !*user) user = "user";
    buf_append_str(dir, tmp);
    buf_append_str(dir, "\\octopus-signal-");
    buf_append_str(dir, user);
#else
    tmp = os_getenv("TMPDIR");
    if (!tmp || !*tmp) tmp = "/tmp";
    user = os_getenv("USER");
    if (!user || !*user) {
        struct passwd *pw = getpwuid(getuid());
        user = (pw && pw->pw_name) ? pw->pw_name : "user";
    }
    size_t tlen = strlen(tmp);
    while (tlen > 1 && tmp[tlen - 1] == '/') tlen--;
    buf_append(dir, tmp, tlen);
    buf_append_str(dir, "/octopus-signal-");
    buf_append_str(dir, user);
#endif
}

static int throttle_should_send(const char *item, const char *channel, const char *payload, size_t payload_len,
                                int min_interval_ms, int64_t now_ms) {
    Buf key;
    buf_init(&key);
    buf_append_str(&key, item ? item : "");
    buf_append_ch(&key, '\n');
    buf_append_str(&key, channel ? channel : "");

    char key_hex[33], payload_hex[33];
    fnv1a_128_hex(key.data ? key.data : "", key.len, key_hex);
    fnv1a_128_hex(payload ? payload : "", payload_len, payload_hex);
    buf_free(&key);

    Buf dir, file;
    buf_init(&dir);
    buf_init(&file);
    get_throttle_dir(&dir);
    buf_append(&file, dir.data, dir.len);
#if defined(_WIN32)
    buf_append_ch(&file, '\\');
#else
    buf_append_ch(&file, '/');
#endif
    buf_append(&file, key_hex, 24);

    FILE *fp = fopen(file.data, "rb");
    if (fp) {
        char line[128];
        size_t n = fread(line, 1, sizeof(line) - 1, fp);
        fclose(fp);
        line[n] = '\0';
        char *sp = strchr(line, ' ');
        if (sp) {
            *sp = '\0';
            char *endp = NULL;
            long long last = strtoll(line, &endp, 10);
            if (endp && *endp == '\0') {
                char *saved_hash = sp + 1;
                size_t slen = strlen(saved_hash);
                while (slen > 0 && (saved_hash[slen - 1] == '\n' || saved_hash[slen - 1] == '\r')) saved_hash[--slen] = '\0';
                int64_t elapsed = now_ms - (int64_t)last;
                if (elapsed >= 0 && (elapsed < min_interval_ms || (elapsed < REPEAT_WINDOW_MS && strcmp(saved_hash, payload_hex) == 0))) {
                    buf_free(&dir);
                    buf_free(&file);
                    return 0;
                }
            }
        }
    }

#if defined(_WIN32)
    (void)_mkdir(dir.data);
#else
    (void)mkdir(dir.data, 0700);
#endif
    fp = fopen(file.data, "wb");
    if (fp) {
        fprintf(fp, "%lld %s", (long long)now_ms, payload_hex);
        fclose(fp);
    }

    buf_free(&dir);
    buf_free(&file);
    return 1;
}

/* ========================================================================== */
/* Signal IPC transport (Unix domain socket / Windows named pipe)             */
/* ========================================================================== */

static void close_socket(os_socket_t s) {
#if defined(_WIN32)
    closesocket(s);
#else
    close(s);
#endif
}

static int ipc_try_send(const char *endpoint, const char *data, size_t len, int timeout_ms) {
    if (!endpoint || !*endpoint) return 0;
#if defined(_WIN32)
    if (strncmp(endpoint, "\\\\.\\pipe\\", 9) != 0) return 0;
    if (!WaitNamedPipeA(endpoint, (DWORD)timeout_ms)) {
        /* Try opening directly in case server accepts without WaitNamedPipe */
    }
    HANDLE h = CreateFileA(endpoint, GENERIC_WRITE, 0, NULL, OPEN_EXISTING, 0, NULL);
    if (h == INVALID_HANDLE_VALUE) return 0;
    size_t sent = 0;
    while (sent < len) {
        DWORD chunk = (len - sent > 65536) ? 65536 : (DWORD)(len - sent);
        DWORD written = 0;
        if (!WriteFile(h, data + sent, chunk, &written, NULL) || written == 0) {
            CloseHandle(h);
            return 0;
        }
        sent += written;
    }
    FlushFileBuffers(h);
    CloseHandle(h);
    return 1;
#else
    struct sockaddr_un addr;
    memset(&addr, 0, sizeof(addr));
    if (strlen(endpoint) >= sizeof(addr.sun_path)) return 0;
    addr.sun_family = AF_UNIX;
    memcpy(addr.sun_path, endpoint, strlen(endpoint) + 1);

    int fd = socket(AF_UNIX, SOCK_STREAM, 0);
    if (fd < 0) return 0;

    int flags = fcntl(fd, F_GETFL, 0);
    if (flags >= 0) (void)fcntl(fd, F_SETFL, flags | O_NONBLOCK);

    int64_t deadline = now_mono_ms() + timeout_ms;
    int rc = connect(fd, (struct sockaddr *)&addr, sizeof(addr));
    if (rc < 0) {
        if (errno != EINPROGRESS && errno != EAGAIN) {
            close(fd);
            return 0;
        }
        int rem = (int)(deadline - now_mono_ms());
        if (rem < 1) rem = 1;
        struct pollfd pfd = { .fd = fd, .events = POLLOUT };
        if (poll(&pfd, 1, rem) <= 0) { close(fd); return 0; }
        int err = 0;
        socklen_t elen = sizeof(err);
        if (getsockopt(fd, SOL_SOCKET, SO_ERROR, &err, &elen) < 0 || err != 0) {
            close(fd);
            return 0;
        }
    }

    size_t sent = 0;
    while (sent < len) {
        int rem = (int)(deadline - now_mono_ms());
        if (rem <= 0) { close(fd); return 0; }
        struct pollfd pfd = { .fd = fd, .events = POLLOUT };
        int pr = poll(&pfd, 1, rem);
        if (pr <= 0) { close(fd); return 0; }
        ssize_t n = send(fd, data + sent, len - sent, 0);
        if (n < 0) {
            if (errno == EINTR || errno == EAGAIN) continue;
            close(fd);
            return 0;
        }
        if (n == 0) { close(fd); return 0; }
        sent += (size_t)n;
    }
    shutdown(fd, SHUT_WR);
    close(fd);
    return 1;
#endif
}

/* ========================================================================== */
/* Bounded stdin reader with 2s timeout                                       */
/* ========================================================================== */

static int read_stdin_bounded(Buf *out, size_t max_bytes, int timeout_ms) {
#if defined(_WIN32)
    (void)timeout_ms;
    HANDLE h = GetStdHandle(STD_INPUT_HANDLE);
    if (h == INVALID_HANDLE_VALUE || h == NULL) return 1;
    char chunk[65536];
    for (;;) {
        DWORD n = 0;
        if (!ReadFile(h, chunk, sizeof(chunk), &n, NULL) || n == 0) break;
        if (out->len + n > max_bytes) { out->len = 0; if (out->data) out->data[0] = '\0'; return 1; }
        if (!buf_append(out, chunk, n)) return 0;
    }
    return 1;
#else
    int fd = STDIN_FILENO;
    int64_t deadline = now_mono_ms() + timeout_ms;
    char chunk[65536];
    for (;;) {
        int rem = (int)(deadline - now_mono_ms());
        if (rem <= 0) {
            out->len = 0;
            if (out->data) out->data[0] = '\0';
            return 1;
        }
        struct pollfd pfd = { .fd = fd, .events = POLLIN };
        int pr = poll(&pfd, 1, rem);
        if (pr < 0) {
            if (errno == EINTR) continue;
            return 1;
        }
        if (pr == 0) {
            out->len = 0;
            if (out->data) out->data[0] = '\0';
            return 1;
        }
        ssize_t n = read(fd, chunk, sizeof(chunk));
        if (n < 0) {
            if (errno == EINTR) continue;
            return 1;
        }
        if (n == 0) break;
        if (out->len + (size_t)n > max_bytes) {
            out->len = 0;
            if (out->data) out->data[0] = '\0';
            return 1;
        }
        if (!buf_append(out, chunk, (size_t)n)) return 0;
    }
    return 1;
#endif
}

/* ========================================================================== */
/* Chained command parser and runner                                          */
/* ========================================================================== */

typedef struct {
    char *shell;
    char **argv;
    size_t argc;
} ChainCmd;

static void chain_free(ChainCmd *c) {
    free(c->shell);
    for (size_t i = 0; i < c->argc; i++) free(c->argv[i]);
    free(c->argv);
    memset(c, 0, sizeof(*c));
}

static int chain_parse(const char *json, ChainCmd *out) {
    memset(out, 0, sizeof(*out));
    if (is_blank(json)) return 0;
    size_t jlen = strlen(json);
    size_t vs = 0, ve = 0;

    if (json_find_top_property(json, jlen, "shell", &vs, &ve)) {
        if (vs < ve && json[vs] == '"') {
            Buf s;
            buf_init(&s);
            size_t p = vs;
            if (json_parse_string(json, ve, &p, &s) && s.len > 0) {
                out->shell = s.data;
                return 1;
            }
            buf_free(&s);
        }
    }

    if (json_find_top_property(json, jlen, "argv", &vs, &ve)) {
        if (vs < ve && json[vs] == '[') {
            size_t p = vs + 1;
            skip_ws(json, ve, &p);
            if (p < ve && json[p] == ']') return 0;
            while (p < ve) {
                skip_ws(json, ve, &p);
                if (p < ve && json[p] == '"') {
                    Buf item;
                    buf_init(&item);
                    if (!json_parse_string(json, ve, &p, &item)) { buf_free(&item); chain_free(out); return 0; }
                    char **na = (char **)realloc(out->argv, (out->argc + 1) * sizeof(char *));
                    if (!na) { buf_free(&item); chain_free(out); return 0; }
                    out->argv = na;
                    out->argv[out->argc++] = item.data ? item.data : strdup("");
                } else {
                    if (!json_skip_value(json, ve, &p, 0)) { chain_free(out); return 0; }
                }
                skip_ws(json, ve, &p);
                if (p < ve && json[p] == ',') { p++; continue; }
                if (p < ve && json[p] == ']') break;
                chain_free(out);
                return 0;
            }
            if (out->argc > 0 && out->argv[0] && out->argv[0][0] != '\0') return 1;
            chain_free(out);
        }
    }
    return 0;
}

static int quote_for_shell(Buf *b, const char *val) {
#if defined(_WIN32)
    if (!buf_append_ch(b, '"')) return 0;
    for (const char *p = val; *p; p++) {
        if (*p == '"') { if (!buf_append(b, "\\\"", 2)) return 0; }
        else { if (!buf_append_ch(b, *p)) return 0; }
    }
    return buf_append_ch(b, '"');
#else
    if (!buf_append_ch(b, '\'')) return 0;
    for (const char *p = val; *p; p++) {
        if (*p == '\'') { if (!buf_append(b, "'\\''", 4)) return 0; }
        else { if (!buf_append_ch(b, *p)) return 0; }
    }
    return buf_append_ch(b, '\'');
#endif
}

static int run_chain_command(const ChainCmd *cmd, const char *stdin_data, size_t stdin_len,
                             const char *extra_arg, Buf *stdout_out) {
#if defined(_WIN32)
    /* Strip forwarder-only environment variables before CreateProcess */
    SetEnvironmentVariableA("OCTOPUS_SIGNAL_TOKEN", NULL);
    SetEnvironmentVariableA("OCTOPUS_SIGNAL_CHAIN", NULL);
    SetEnvironmentVariableA("OCTOPUS_SIGNAL_ENDPOINT", NULL);

    Buf cmdline;
    buf_init(&cmdline);
    if (cmd->shell) {
        const char *comspec = os_getenv("ComSpec");
        if (!comspec || !*comspec) comspec = "cmd.exe";
        buf_append_str(&cmdline, comspec);
        buf_append_str(&cmdline, " /d /s /c \"");
        buf_append_str(&cmdline, cmd->shell);
        if (extra_arg) {
            buf_append_ch(&cmdline, ' ');
            quote_for_shell(&cmdline, extra_arg);
        }
        buf_append_ch(&cmdline, '"');
    } else {
        for (size_t i = 0; i < cmd->argc; i++) {
            if (i > 0) buf_append_ch(&cmdline, ' ');
            quote_for_shell(&cmdline, cmd->argv[i]);
        }
        if (extra_arg) {
            buf_append_ch(&cmdline, ' ');
            quote_for_shell(&cmdline, extra_arg);
        }
    }

    SECURITY_ATTRIBUTES sa = { sizeof(sa), NULL, TRUE };
    HANDLE in_r = NULL, in_w = NULL, out_r = NULL, out_w = NULL;
    if (!CreatePipe(&in_r, &in_w, &sa, 0) || !CreatePipe(&out_r, &out_w, &sa, 0)) {
        buf_free(&cmdline);
        return 1;
    }
    SetHandleInformation(in_w, HANDLE_FLAG_INHERIT, 0);
    SetHandleInformation(out_r, HANDLE_FLAG_INHERIT, 0);

    STARTUPINFOA si;
    ZeroMemory(&si, sizeof(si));
    si.cb = sizeof(si);
    si.dwFlags = STARTF_USESTDHANDLES;
    si.hStdInput = in_r;
    si.hStdOutput = out_w;
    si.hStdError = GetStdHandle(STD_ERROR_HANDLE);

    PROCESS_INFORMATION pi;
    ZeroMemory(&pi, sizeof(pi));
    BOOL ok = CreateProcessA(NULL, cmdline.data, NULL, NULL, TRUE, 0, NULL, NULL, &si, &pi);
    CloseHandle(in_r);
    CloseHandle(out_w);
    buf_free(&cmdline);
    if (!ok) {
        CloseHandle(in_w);
        CloseHandle(out_r);
        return 1;
    }

    if (stdin_data && stdin_len > 0) {
        size_t sent = 0;
        while (sent < stdin_len) {
            DWORD chunk = (stdin_len - sent > 65536) ? 65536 : (DWORD)(stdin_len - sent);
            DWORD wr = 0;
            if (!WriteFile(in_w, stdin_data + sent, chunk, &wr, NULL) || wr == 0) break;
            sent += wr;
        }
    }
    CloseHandle(in_w);

    char rbuf[8192];
    DWORD nr = 0;
    while (ReadFile(out_r, rbuf, sizeof(rbuf), &nr, NULL) && nr > 0) {
        if (stdout_out) buf_append(stdout_out, rbuf, nr);
    }
    CloseHandle(out_r);

    DWORD wait = WaitForSingleObject(pi.hProcess, CHAIN_TIMEOUT_MS);
    DWORD exit_code = 1;
    if (wait == WAIT_OBJECT_0) {
        GetExitCodeProcess(pi.hProcess, &exit_code);
    } else {
        TerminateProcess(pi.hProcess, 1);
    }
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return (int)exit_code;
#else
    int in_pipe[2], out_pipe[2];
    if (pipe(in_pipe) != 0) return 1;
    if (pipe(out_pipe) != 0) { close(in_pipe[0]); close(in_pipe[1]); return 1; }

    Buf shell_cmd;
    buf_init(&shell_cmd);
    if (cmd->shell) {
        buf_append_str(&shell_cmd, cmd->shell);
        if (extra_arg) {
            buf_append_ch(&shell_cmd, ' ');
            quote_for_shell(&shell_cmd, extra_arg);
        }
    }

    pid_t pid = fork();
    if (pid < 0) {
        buf_free(&shell_cmd);
        close(in_pipe[0]); close(in_pipe[1]);
        close(out_pipe[0]); close(out_pipe[1]);
        return 1;
    }

    if (pid == 0) {
        /* Child process: new process group for clean timeout kill */
        (void)setpgid(0, 0);
        dup2(in_pipe[0], STDIN_FILENO);
        dup2(out_pipe[1], STDOUT_FILENO);
        close(in_pipe[0]); close(in_pipe[1]);
        close(out_pipe[0]); close(out_pipe[1]);

        unsetenv("OCTOPUS_SIGNAL_TOKEN");
        unsetenv("OCTOPUS_SIGNAL_CHAIN");
        unsetenv("OCTOPUS_SIGNAL_ENDPOINT");

        if (cmd->shell) {
            char *args[4] = { "/bin/sh", "-c", shell_cmd.data ? shell_cmd.data : "", NULL };
            execv("/bin/sh", args);
        } else {
            size_t total = cmd->argc + (extra_arg ? 1 : 0);
            char **args = (char **)calloc(total + 1, sizeof(char *));
            if (args) {
                for (size_t i = 0; i < cmd->argc; i++) args[i] = cmd->argv[i];
                if (extra_arg) args[cmd->argc] = (char *)extra_arg;
                args[total] = NULL;
                execvp(args[0], args);
            }
        }
        _exit(127);
    }

    /* Parent */
    buf_free(&shell_cmd);
    close(in_pipe[0]);
    close(out_pipe[1]);

    int in_fd = in_pipe[1];
    int out_fd = out_pipe[0];
    int fl = fcntl(in_fd, F_GETFL, 0);
    if (fl >= 0) fcntl(in_fd, F_SETFL, fl | O_NONBLOCK);
    fl = fcntl(out_fd, F_GETFL, 0);
    if (fl >= 0) fcntl(out_fd, F_SETFL, fl | O_NONBLOCK);

    size_t written = 0;
    if (!stdin_data || stdin_len == 0) {
        close(in_fd);
        in_fd = -1;
    }

    int64_t deadline = now_mono_ms() + CHAIN_TIMEOUT_MS;
    char rbuf[8192];
    int timed_out = 0;

    while (in_fd >= 0 || out_fd >= 0) {
        int rem = (int)(deadline - now_mono_ms());
        if (rem <= 0) { timed_out = 1; break; }

        struct pollfd pfds[2];
        int nfds = 0;
        int in_idx = -1, out_idx = -1;
        if (in_fd >= 0) { in_idx = nfds; pfds[nfds].fd = in_fd; pfds[nfds].events = POLLOUT; nfds++; }
        if (out_fd >= 0) { out_idx = nfds; pfds[nfds].fd = out_fd; pfds[nfds].events = POLLIN; nfds++; }

        int pr = poll(pfds, (nfds_t)nfds, rem);
        if (pr < 0) {
            if (errno == EINTR) continue;
            break;
        }
        if (pr == 0) { timed_out = 1; break; }

        if (in_idx >= 0 && (pfds[in_idx].revents & (POLLOUT | POLLERR | POLLHUP))) {
            ssize_t n = write(in_fd, stdin_data + written, stdin_len - written);
            if (n > 0) {
                written += (size_t)n;
                if (written >= stdin_len) { close(in_fd); in_fd = -1; }
            } else if (n < 0 && errno != EAGAIN && errno != EINTR) {
                close(in_fd);
                in_fd = -1;
            }
        }
        if (out_idx >= 0 && (pfds[out_idx].revents & (POLLIN | POLLHUP | POLLERR))) {
            ssize_t n = read(out_fd, rbuf, sizeof(rbuf));
            if (n > 0) {
                if (stdout_out) buf_append(stdout_out, rbuf, (size_t)n);
            } else if (n == 0 || (n < 0 && errno != EAGAIN && errno != EINTR)) {
                close(out_fd);
                out_fd = -1;
            }
        }
    }

    if (in_fd >= 0) close(in_fd);
    if (out_fd >= 0) close(out_fd);

    int status = 0;
    if (!timed_out) {
        while (now_mono_ms() < deadline) {
            pid_t w = waitpid(pid, &status, WNOHANG);
            if (w == pid) {
                if (WIFEXITED(status)) return WEXITSTATUS(status);
                return 1;
            }
            if (w < 0) break;
            struct timespec sl = { 0, 5000000 }; /* 5ms */
            nanosleep(&sl, NULL);
        }
        timed_out = 1;
    }

    if (timed_out) {
        kill(-pid, SIGKILL);
        kill(pid, SIGKILL);
        (void)waitpid(pid, &status, 0);
        return 1;
    }
    return 1;
#endif
}

/* ========================================================================== */
/* Forwarder modes: statusline | hook | notify                                */
/* ========================================================================== */

enum { MODE_STATUSLINE = 1, MODE_HOOK = 2, MODE_NOTIFY = 3 };

static int run_forwarder(int argc, char **argv) {
    if (argc < 2) return 0;
    int mode = 0;
    if (strcmp(argv[1], "statusline") == 0) mode = MODE_STATUSLINE;
    else if (strcmp(argv[1], "hook") == 0) mode = MODE_HOOK;
    else if (strcmp(argv[1], "notify") == 0) mode = MODE_NOTIFY;
    else return 0;

    const char *agent = NULL, *channel = NULL, *reply = NULL, *arg_payload = NULL;
    int min_interval = 0;

    for (int i = 2; i < argc; i++) {
        const char *val = (i + 1 < argc) ? argv[i + 1] : NULL;
        if (strcmp(argv[i], "--agent") == 0 && val) { agent = val; i++; }
        else if (strcmp(argv[i], "--channel") == 0 && val) { channel = val; i++; }
        else if (strcmp(argv[i], "--min-interval") == 0 && val) {
            char *ep = NULL;
            long ms = strtol(val, &ep, 10);
            if (ep && *ep == '\0' && ms >= 0) { min_interval = (int)ms; i++; }
            else arg_payload = argv[i];
        } else if (strcmp(argv[i], "--reply") == 0 && val) { reply = val; i++; }
        else { arg_payload = argv[i]; }
    }

    if (!agent || !*agent || !channel || !*channel) return 0;

    Buf payload;
    buf_init(&payload);
    if (mode == MODE_NOTIFY) {
        if (arg_payload) buf_append_str(&payload, arg_payload);
    } else {
        read_stdin_bounded(&payload, MAX_PAYLOAD_BYTES, STDIN_READ_TIMEOUT_MS);
    }

    const char *endpoint = os_getenv("OCTOPUS_SIGNAL_ENDPOINT");
    const char *token = os_getenv("OCTOPUS_SIGNAL_TOKEN");
    const char *item = os_getenv("OCTOPUS_ITEM_ID");
    const char *link_id = os_getenv("OCTOPUS_SIGNAL_LINK_ID");
    const char *acct_var = os_getenv("OCTOPUS_SIGNAL_ACCOUNT_VAR");
    const char *account = (acct_var && *acct_var) ? os_getenv(acct_var) : NULL;
    const char *chain_json = os_getenv("OCTOPUS_SIGNAL_CHAIN");

    if (endpoint && *endpoint && (payload.len > 0 || mode == MODE_HOOK)) {
        int64_t ts = now_unix_ms();
        if (throttle_should_send(item ? item : "", channel, payload.data ? payload.data : "", payload.len, min_interval, ts)) {
            Buf env_json;
            buf_init(&env_json);
            buf_append_str(&env_json, "{\"v\":");
            buf_append_i64(&env_json, ENVELOPE_VERSION);
            buf_append_str(&env_json, ",\"token\":");
            buf_append_json_cstr(&env_json, token ? token : "");
            buf_append_str(&env_json, ",\"item\":");
            buf_append_json_cstr(&env_json, item ? item : "");
            buf_append_str(&env_json, ",\"agent\":");
            buf_append_json_cstr(&env_json, agent);
            buf_append_str(&env_json, ",\"channel\":");
            buf_append_json_cstr(&env_json, channel);
            buf_append_str(&env_json, ",\"account\":");
            buf_append_json_cstr(&env_json, account ? account : "");
            if (!is_blank(link_id)) {
                buf_append_str(&env_json, ",\"link\":");
                buf_append_json_cstr(&env_json, link_id);
            }
            buf_append_str(&env_json, ",\"ts\":");
            buf_append_i64(&env_json, ts);
            buf_append_str(&env_json, ",\"payload\":");
            buf_append_json_string(&env_json, payload.data ? payload.data : "", payload.len);
            buf_append_ch(&env_json, '}');

            (void)ipc_try_send(endpoint, env_json.data, env_json.len, IPC_SEND_TIMEOUT_MS);
            buf_free(&env_json);
        }
    }

    ChainCmd chain;
    int has_chain = chain_parse(chain_json, &chain);
    int exit_code = 0;

    if (mode == MODE_STATUSLINE && has_chain) {
        Buf out;
        buf_init(&out);
        exit_code = run_chain_command(&chain, payload.data ? payload.data : "", payload.len, NULL, &out);
        if (out.len > 0) {
            (void)fwrite(out.data, 1, out.len, stdout);
            fflush(stdout);
        }
        buf_free(&out);
    } else if (mode == MODE_NOTIFY && has_chain) {
        (void)run_chain_command(&chain, NULL, 0, payload.data ? payload.data : "", NULL);
        exit_code = 0;
    } else if (mode == MODE_HOOK && reply) {
        (void)fwrite(reply, 1, strlen(reply), stdout);
        fflush(stdout);
        exit_code = 0;
    }

    if (has_chain) chain_free(&chain);
    buf_free(&payload);
    return exit_code;
}

/* ========================================================================== */
/* MCP stdio-to-loopback-HTTP/1.1 bridge (--mcp)                              */
/* ========================================================================== */

typedef struct {
    int is_ipv6;
    struct in_addr v4;
    struct in6_addr v6;
    int port;
    char host_header[128];
    char path_and_query[1024];
} LoopbackEndpoint;

static int parse_loopback_endpoint(const char *url, LoopbackEndpoint *ep) {
    memset(ep, 0, sizeof(*ep));
    if (!url) return 0;
    while (*url && isspace((unsigned char)*url)) url++;
    size_t ulen = strlen(url);
    while (ulen > 0 && isspace((unsigned char)url[ulen - 1])) ulen--;
    if (ulen < 8 || ascii_strncasecmp(url, "http://", 7) != 0) return 0;

    const char *rest = url + 7;
    size_t rlen = ulen - 7;
    size_t path_start = rlen;
    for (size_t i = 0; i < rlen; i++) {
        if (rest[i] == '/' || rest[i] == '?' || rest[i] == '#') {
            path_start = i;
            break;
        }
    }

    size_t auth_len = path_start;
    if (auth_len == 0 || auth_len >= sizeof(ep->host_header)) return 0;
    for (size_t i = 0; i < auth_len; i++) {
        if (rest[i] == '@' || rest[i] == '\r' || rest[i] == '\n' || rest[i] == ' ') return 0;
    }
    memcpy(ep->host_header, rest, auth_len);
    ep->host_header[auth_len] = '\0';

    /* Path & query (strip #fragment) */
    size_t pq_len = rlen - path_start;
    for (size_t i = 0; i < pq_len; i++) {
        if (rest[path_start + i] == '#') { pq_len = i; break; }
        if (rest[path_start + i] == '\r' || rest[path_start + i] == '\n' || rest[path_start + i] == ' ') return 0;
    }
    if (pq_len == 0) {
        strcpy(ep->path_and_query, "/");
    } else if (rest[path_start] == '/') {
        if (pq_len >= sizeof(ep->path_and_query)) return 0;
        memcpy(ep->path_and_query, rest + path_start, pq_len);
        ep->path_and_query[pq_len] = '\0';
    } else {
        if (pq_len + 1 >= sizeof(ep->path_and_query)) return 0;
        ep->path_and_query[0] = '/';
        memcpy(ep->path_and_query + 1, rest + path_start, pq_len);
        ep->path_and_query[pq_len + 1] = '\0';
    }

    char host[128];
    int port = 80;
    if (ep->host_header[0] == '[') {
        const char *rb = strchr(ep->host_header, ']');
        if (!rb || rb == ep->host_header + 1) return 0;
        size_t hlen = (size_t)(rb - (ep->host_header + 1));
        if (hlen >= sizeof(host)) return 0;
        memcpy(host, ep->host_header + 1, hlen);
        host[hlen] = '\0';
        if (rb[1] != '\0') {
            if (rb[1] != ':') return 0;
            char *endp = NULL;
            long p = strtol(rb + 2, &endp, 10);
            if (!endp || *endp != '\0' || p < 1 || p > 65535) return 0;
            port = (int)p;
        }
    } else {
        const char *colon = strrchr(ep->host_header, ':');
        if (colon) {
            size_t hlen = (size_t)(colon - ep->host_header);
            if (hlen == 0 || hlen >= sizeof(host)) return 0;
            memcpy(host, ep->host_header, hlen);
            host[hlen] = '\0';
            char *endp = NULL;
            long p = strtol(colon + 1, &endp, 10);
            if (!endp || *endp != '\0' || p < 1 || p > 65535) return 0;
            port = (int)p;
        } else {
            strcpy(host, ep->host_header);
        }
    }

    ep->port = port;
    if (ascii_strcasecmp(host, "localhost") == 0) {
        ep->is_ipv6 = 0;
        ep->v4.s_addr = htonl(INADDR_LOOPBACK);
        return 1;
    }
    if (inet_pton(AF_INET, host, &ep->v4) == 1) {
        if ((ntohl(ep->v4.s_addr) >> 24) != 127) return 0;
        ep->is_ipv6 = 0;
        return 1;
    }
    if (inet_pton(AF_INET6, host, &ep->v6) == 1) {
        static const unsigned char lo6[16] = {0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,1};
        if (memcmp(&ep->v6, lo6, 16) != 0) return 0;
        ep->is_ipv6 = 1;
        return 1;
    }
    return 0;
}

static int sock_wait_io(os_socket_t s, int want_write, int timeout_ms) {
#if defined(_WIN32)
    WSAPOLLFD pfd;
    pfd.fd = s;
    pfd.events = want_write ? POLLOUT : POLLIN;
    pfd.revents = 0;
    return WSAPoll(&pfd, 1, timeout_ms);
#else
    struct pollfd pfd;
    pfd.fd = s;
    pfd.events = want_write ? POLLOUT : POLLIN;
    pfd.revents = 0;
    return poll(&pfd, 1, timeout_ms);
#endif
}

static int decode_chunked(const char *data, size_t len, Buf *out) {
    size_t pos = 0;
    while (pos < len) {
        size_t line_end = len;
        for (size_t i = pos; i + 1 < len; i++) {
            if (data[i] == '\r' && data[i + 1] == '\n') { line_end = i; break; }
        }
        if (line_end == len) break;
        char size_str[64];
        size_t slen = line_end - pos;
        if (slen >= sizeof(size_str)) slen = sizeof(size_str) - 1;
        memcpy(size_str, data + pos, slen);
        size_str[slen] = '\0';
        char *semi = strchr(size_str, ';');
        if (semi) *semi = '\0';
        char *ep = NULL;
        long chunk_sz = strtol(size_str, &ep, 16);
        if (chunk_sz < 0) break;
        pos = line_end + 2;
        if (chunk_sz == 0) break;
        size_t avail = ((size_t)chunk_sz < len - pos) ? (size_t)chunk_sz : (len - pos);
        if (!buf_append(out, data + pos, avail)) return 0;
        pos += avail;
        if (pos + 2 <= len && data[pos] == '\r' && data[pos + 1] == '\n') pos += 2;
    }
    return 1;
}

static int mcp_http_post(const LoopbackEndpoint *ep, const char *token, const char *body, size_t body_len,
                         int *out_status, Buf *out_body, char *err_buf, size_t err_cap) {
    *out_status = 0;
    err_buf[0] = '\0';

    os_socket_t s = socket(ep->is_ipv6 ? AF_INET6 : AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (s == OS_INVALID_SOCKET) {
        snprintf(err_buf, err_cap, "socket failed");
        return 0;
    }

    int one = 1;
    (void)setsockopt(s, IPPROTO_TCP, TCP_NODELAY, (const char *)&one, sizeof(one));

#if defined(_WIN32)
    u_long nb = 1;
    ioctlsocket(s, FIONBIO, &nb);
#else
    int fl = fcntl(s, F_GETFL, 0);
    if (fl >= 0) (void)fcntl(s, F_SETFL, fl | O_NONBLOCK);
#endif

    int64_t deadline = now_mono_ms() + MCP_REQUEST_TIMEOUT_MS;
    int rc;
    if (ep->is_ipv6) {
        struct sockaddr_in6 a6;
        memset(&a6, 0, sizeof(a6));
        a6.sin6_family = AF_INET6;
        a6.sin6_addr = ep->v6;
        a6.sin6_port = htons((uint16_t)ep->port);
        rc = connect(s, (struct sockaddr *)&a6, sizeof(a6));
    } else {
        struct sockaddr_in a4;
        memset(&a4, 0, sizeof(a4));
        a4.sin_family = AF_INET;
        a4.sin_addr = ep->v4;
        a4.sin_port = htons((uint16_t)ep->port);
        rc = connect(s, (struct sockaddr *)&a4, sizeof(a4));
    }

    if (rc != 0) {
#if defined(_WIN32)
        int werr = WSAGetLastError();
        if (werr != WSAEWOULDBLOCK && werr != WSAEINPROGRESS) {
            snprintf(err_buf, err_cap, "connect failed (%d)", werr);
            close_socket(s);
            return 0;
        }
#else
        if (errno != EINPROGRESS && errno != EAGAIN) {
            snprintf(err_buf, err_cap, "connect failed: %s", strerror(errno));
            close_socket(s);
            return 0;
        }
#endif
        int rem = (int)(deadline - now_mono_ms());
        if (rem < 1) rem = 1;
        if (sock_wait_io(s, 1, rem) <= 0) {
            snprintf(err_buf, err_cap, "connect timed out");
            close_socket(s);
            return 0;
        }
        int serr = 0;
        socklen_t slen = sizeof(serr);
        if (getsockopt(s, SOL_SOCKET, SO_ERROR, (char *)&serr, &slen) != 0 || serr != 0) {
            snprintf(err_buf, err_cap, "connect refused (%d)", serr);
            close_socket(s);
            return 0;
        }
    }

    Buf req;
    buf_init(&req);
    buf_append_str(&req, "POST ");
    buf_append_str(&req, ep->path_and_query);
    buf_append_str(&req, " HTTP/1.1\r\nHost: ");
    buf_append_str(&req, ep->host_header);
    buf_append_str(&req, "\r\nAccept: application/json\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: ");
    buf_append_i64(&req, (int64_t)body_len);
    buf_append_str(&req, "\r\nConnection: close\r\n");
    if (!is_blank(token)) {
        buf_append_str(&req, "Authorization: Bearer ");
        buf_append_str(&req, token);
        buf_append_str(&req, "\r\n");
    }
    buf_append_str(&req, "\r\n");
    buf_append(&req, body, body_len);

    size_t sent = 0;
    while (sent < req.len) {
        int rem = (int)(deadline - now_mono_ms());
        if (rem <= 0) { snprintf(err_buf, err_cap, "write timed out"); buf_free(&req); close_socket(s); return 0; }
        if (sock_wait_io(s, 1, rem) <= 0) { snprintf(err_buf, err_cap, "write failed"); buf_free(&req); close_socket(s); return 0; }
        int chunk = (req.len - sent > 65536) ? 65536 : (int)(req.len - sent);
        int n = (int)send(s, req.data + sent, (size_t)chunk, 0);
        if (n <= 0) {
#if !defined(_WIN32)
            if (n < 0 && (errno == EINTR || errno == EAGAIN)) continue;
#endif
            snprintf(err_buf, err_cap, "send failed");
            buf_free(&req);
            close_socket(s);
            return 0;
        }
        sent += (size_t)n;
    }
    buf_free(&req);

    Buf raw;
    buf_init(&raw);
    char rbuf[8192];
    ssize_t header_end = -1;
    while (header_end < 0) {
        int rem = (int)(deadline - now_mono_ms());
        if (rem <= 0) { snprintf(err_buf, err_cap, "read timed out"); buf_free(&raw); close_socket(s); return 0; }
        if (sock_wait_io(s, 0, rem) <= 0) { snprintf(err_buf, err_cap, "read failed"); buf_free(&raw); close_socket(s); return 0; }
        int n = (int)recv(s, rbuf, sizeof(rbuf), 0);
        if (n <= 0) {
#if !defined(_WIN32)
            if (n < 0 && (errno == EINTR || errno == EAGAIN)) continue;
#endif
            snprintf(err_buf, err_cap, "unexpected EOF reading headers");
            buf_free(&raw);
            close_socket(s);
            return 0;
        }
        if (raw.len + (size_t)n > MAX_MCP_BYTES) {
            snprintf(err_buf, err_cap, "headers too large");
            buf_free(&raw);
            close_socket(s);
            return 0;
        }
        buf_append(&raw, rbuf, (size_t)n);
        for (size_t i = 0; i + 3 < raw.len; i++) {
            if (raw.data[i] == '\r' && raw.data[i + 1] == '\n' && raw.data[i + 2] == '\r' && raw.data[i + 3] == '\n') {
                header_end = (ssize_t)i;
                break;
            }
        }
    }

    /* Parse status line & headers */
    raw.data[header_end] = '\0';
    int status_code = 0;
    long content_length = -1;
    int chunked = 0;

    char *line = raw.data;
    int line_no = 0;
    while (line) {
        char *next = strstr(line, "\r\n");
        if (next) { *next = '\0'; next += 2; }
        if (line_no == 0) {
            char *sp = strchr(line, ' ');
            if (sp) status_code = (int)strtol(sp + 1, NULL, 10);
        } else {
            char *colon = strchr(line, ':');
            if (colon) {
                *colon = '\0';
                const char *val = colon + 1;
                while (*val == ' ' || *val == '\t') val++;
                if (ascii_strcasecmp(line, "Content-Length") == 0) {
                    content_length = strtol(val, NULL, 10);
                } else if (ascii_strcasecmp(line, "Transfer-Encoding") == 0) {
                    for (const char *p = val; *p; p++) {
                        if (ascii_strncasecmp(p, "chunked", 7) == 0) { chunked = 1; break; }
                    }
                }
            }
        }
        line = next;
        line_no++;
    }

    if (status_code <= 0) {
        snprintf(err_buf, err_cap, "malformed HTTP status line");
        buf_free(&raw);
        close_socket(s);
        return 0;
    }

    Buf body_raw;
    buf_init(&body_raw);
    size_t body_off = (size_t)header_end + 4;
    if (raw.len > body_off) {
        buf_append(&body_raw, raw.data + body_off, raw.len - body_off);
    }
    buf_free(&raw);

    if (content_length >= 0) {
        if ((size_t)content_length > MAX_MCP_BYTES) {
            snprintf(err_buf, err_cap, "response too large");
            buf_free(&body_raw);
            close_socket(s);
            return 0;
        }
        while (body_raw.len < (size_t)content_length) {
            int rem = (int)(deadline - now_mono_ms());
            if (rem <= 0) break;
            if (sock_wait_io(s, 0, rem) <= 0) break;
            size_t want = (size_t)content_length - body_raw.len;
            if (want > sizeof(rbuf)) want = sizeof(rbuf);
            int n = (int)recv(s, rbuf, want, 0);
            if (n <= 0) {
#if !defined(_WIN32)
                if (n < 0 && (errno == EINTR || errno == EAGAIN)) continue;
#endif
                break;
            }
            buf_append(&body_raw, rbuf, (size_t)n);
        }
        if (body_raw.len > (size_t)content_length) body_raw.len = (size_t)content_length;
        buf_append(out_body, body_raw.data ? body_raw.data : "", body_raw.len);
    } else {
        for (;;) {
            int rem = (int)(deadline - now_mono_ms());
            if (rem <= 0) break;
            if (sock_wait_io(s, 0, rem) <= 0) break;
            int n = (int)recv(s, rbuf, sizeof(rbuf), 0);
            if (n <= 0) {
#if !defined(_WIN32)
                if (n < 0 && (errno == EINTR || errno == EAGAIN)) continue;
#endif
                break;
            }
            if (body_raw.len + (size_t)n > MAX_MCP_BYTES) {
                snprintf(err_buf, err_cap, "response too large");
                buf_free(&body_raw);
                close_socket(s);
                return 0;
            }
            buf_append(&body_raw, rbuf, (size_t)n);
        }
        if (chunked) {
            decode_chunked(body_raw.data ? body_raw.data : "", body_raw.len, out_body);
        } else {
            buf_append(out_body, body_raw.data ? body_raw.data : "", body_raw.len);
        }
    }

    buf_free(&body_raw);
    close_socket(s);
    *out_status = status_code;
    return 1;
}

static void emit_jsonrpc_error_if_request(const char *req_json, size_t req_len, int code, const char *message) {
    size_t vs = 0, ve = 0;
    if (!json_find_top_property(req_json, req_len, "id", &vs, &ve)) return;
    Buf out;
    buf_init(&out);
    buf_append_str(&out, "{\"jsonrpc\":\"2.0\",\"id\":");
    buf_append(&out, req_json + vs, ve - vs);
    buf_append_str(&out, ",\"error\":{\"code\":");
    buf_append_i64(&out, code);
    buf_append_str(&out, ",\"message\":");
    buf_append_json_cstr(&out, message);
    buf_append_str(&out, "}}\n");
    (void)fwrite(out.data, 1, out.len, stdout);
    fflush(stdout);
    buf_free(&out);
}

static void emit_normalized_single_line(const char *text, size_t len) {
    Buf out;
    buf_init(&out);
    int in_str = 0, esc = 0;
    for (size_t i = 0; i < len; i++) {
        char c = text[i];
        if (in_str) {
            buf_append_ch(&out, c);
            if (esc) esc = 0;
            else if (c == '\\') esc = 1;
            else if (c == '"') in_str = 0;
        } else {
            if (c == '"') { in_str = 1; buf_append_ch(&out, c); }
            else if (c == '\r') { /* drop */ }
            else if (c == '\n') { buf_append_ch(&out, ' '); }
            else { buf_append_ch(&out, c); }
        }
    }
    buf_append_ch(&out, '\n');
    (void)fwrite(out.data, 1, out.len, stdout);
    fflush(stdout);
    buf_free(&out);
}

/* Read one line from stdin (without trailing \r\n). Returns 1 on line, 0 on EOF. */
static int read_stdin_line(Buf *line) {
    line->len = 0;
    if (line->data) line->data[0] = '\0';
    int ch = fgetc(stdin);
    if (ch == EOF) return 0;
    while (ch != EOF && ch != '\n') {
        if (line->len < MAX_MCP_BYTES + 1024) {
            buf_append_ch(line, (char)ch);
        }
        ch = fgetc(stdin);
    }
    if (line->len > 0 && line->data[line->len - 1] == '\r') {
        line->data[--line->len] = '\0';
    }
    return 1;
}

static int read_next_mcp_message(Buf *msg) {
    Buf line;
    buf_init(&line);
    for (;;) {
        if (!read_stdin_line(&line)) { buf_free(&line); return 0; }
        const char *p = line.data ? line.data : "";
        size_t len = line.len;
        while (len > 0 && isspace((unsigned char)*p)) { p++; len--; }
        while (len > 0 && isspace((unsigned char)p[len - 1])) len--;
        if (len == 0) continue;

        if (len >= 15 && ascii_strncasecmp(p, "Content-Length:", 15) == 0) {
            const char *num = p + 15;
            while (*num && isspace((unsigned char)*num)) num++;
            long clen = strtol(num, NULL, 10);
            if (clen <= 0 || clen > MAX_MCP_BYTES) {
                msg->len = 0;
                buf_free(&line);
                return 1;
            }
            /* Consume remaining headers until empty line */
            while (read_stdin_line(&line)) {
                if (line.len == 0) break;
            }
            msg->len = 0;
            if (!buf_reserve(msg, (size_t)clen)) { buf_free(&line); return 0; }
            size_t got = 0;
            while (got < (size_t)clen) {
                size_t n = fread(msg->data + got, 1, (size_t)clen - got, stdin);
                if (n == 0) { buf_free(&line); return 0; }
                got += n;
            }
            msg->len = got;
            msg->data[got] = '\0';
            buf_free(&line);
            return 1;
        }

        if (len > MAX_MCP_BYTES) {
            msg->len = 0;
            buf_free(&line);
            return 1;
        }
        msg->len = 0;
        buf_append(msg, p, len);
        buf_free(&line);
        return 1;
    }
}

static int run_mcp_bridge(int argc, char **argv) {
    const char *url = NULL;
    for (int i = 2; i < argc; i++) {
        if (ascii_strcasecmp(argv[i], "--token") == 0 || ascii_strncasecmp(argv[i], "--token=", 8) == 0) {
            return 1;
        }
        if (strcmp(argv[i], "--url") == 0 && i + 1 < argc) {
            url = argv[++i];
        }
    }
    if (!url) url = os_getenv("OCTOPUS_COLLAB_URL");
    const char *token = os_getenv("OCTOPUS_COLLAB_TOKEN");

    LoopbackEndpoint ep;
    if (is_blank(url) || is_blank(token) || !parse_loopback_endpoint(url, &ep)) {
        return 1;
    }

#if defined(_WIN32)
    WSADATA wsa;
    if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0) return 1;
#endif

    Buf msg;
    buf_init(&msg);
    while (read_next_mcp_message(&msg)) {
        if (msg.len == 0 || is_blank(msg.data)) continue;

        int status = 0;
        Buf resp;
        buf_init(&resp);
        char err[256];
        if (!mcp_http_post(&ep, token, msg.data, msg.len, &status, &resp, err, sizeof(err))) {
            char emsg[320];
            snprintf(emsg, sizeof(emsg), "Octopus collaboration gateway unreachable: %s", err);
            emit_jsonrpc_error_if_request(msg.data, msg.len, -32000, emsg);
        } else if (status == 202 || status == 204) {
            /* Swallow notification acks */
        } else if (status >= 200 && status < 300) {
            if (!is_blank(resp.data)) {
                emit_normalized_single_line(resp.data, resp.len);
            }
        } else {
            char emsg[128];
            snprintf(emsg, sizeof(emsg), "Octopus collaboration gateway returned HTTP %d.", status);
            emit_jsonrpc_error_if_request(msg.data, msg.len, -32000, emsg);
        }
        buf_free(&resp);
    }

    buf_free(&msg);
#if defined(_WIN32)
    WSACleanup();
#endif
    return 0;
}

int main(int argc, char **argv) {
#if defined(_WIN32)
    (void)_setmode(_fileno(stdin), _O_BINARY);
    (void)_setmode(_fileno(stdout), _O_BINARY);
#else
    signal(SIGPIPE, SIG_IGN);
#endif
    if (argc >= 2 && strcmp(argv[1], "--mcp") == 0) {
        return run_mcp_bridge(argc, argv);
    }
    return run_forwarder(argc, argv);
}
