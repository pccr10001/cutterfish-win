/*
 * cf_win_ctl.c - Lightweight Android root control daemon for Windows Host GUI.
 * Connects outbound to QEMU SLIRP host gateway (10.0.2.2:27184), so it works
 * reliably even when ADB (adbd) is toggled OFF by the user.
 *
 * Supported commands (line-based protocol):
 *   PING                       -> PONG
 *   ADB_STATUS                 -> OK ADB=1 or OK ADB=0
 *   ADB_SET 0|1                -> stops/starts adbd, returns OK ADB=0|1
 *   UPLOAD <path> <size>       -> reads <size> raw bytes, writes file, returns OK UPLOAD <size>
 *   INSTALL_APK <path>         -> runs `pm install -r -g <path>`, streams LOG lines, ends OK/ERR
 *   INSTALL_SPLIT <dir>        -> runs `pm install-create/write/commit` for all *.apk in <dir>, streams LOG lines
 *   INSTALL_OBB <tmp> <p> <f>  -> moves uploaded OBB file into /data/media/0/Android/obb/<p>/<f>
 *   FLASH_ZIP <path>           -> runs `/vendor/bin/cf-flash-zip.sh <path>`, streams LOG lines, ends OK/ERR
 *   ROTATE <0..3>              -> enables auto-rotate & injects virtual accelerometer at rot*90 deg
 *   ACCEL <0..359>             -> injects virtual accelerometer gravity vector at <deg> asynchronously
 *   REBOOT                     -> syncs and triggers clean Android reboot
 */
#define _GNU_SOURCE
#include <arpa/inet.h>
#include <errno.h>
#include <fcntl.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#include <pthread.h>
#include <signal.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/wait.h>
#include <unistd.h>

#define HOST_IP   "10.0.2.2"
#define HOST_PORT 27184

/* Coalescing background worker for virtual accelerometer injection (avoids cuttlefish_sensor_injection races) */
static pthread_mutex_t g_accel_mu = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t  g_accel_cv = PTHREAD_COND_INITIALIZER;
static bool g_accel_pending = false;
static bool g_accel_force_autorotate = false;
static int  g_accel_target_deg = 0;

static void *accel_worker_main(void *arg) {
    (void)arg;
    for (;;) {
        int deg = 0;
        bool ensure_auto = false;
        pthread_mutex_lock(&g_accel_mu);
        while (!g_accel_pending) {
            pthread_cond_wait(&g_accel_cv, &g_accel_mu);
        }
        deg = g_accel_target_deg;
        ensure_auto = g_accel_force_autorotate;
        g_accel_pending = false;
        g_accel_force_autorotate = false;
        pthread_mutex_unlock(&g_accel_mu);

        char cmd[256];
        if (ensure_auto) {
            snprintf(cmd, sizeof(cmd),
                "settings put system accelerometer_rotation 1 >/dev/null 2>&1; "
                "wm user-rotation free >/dev/null 2>&1; "
                "/vendor/bin/cuttlefish_sensor_injection rotate %d >/dev/null 2>&1",
                deg);
        } else {
            snprintf(cmd, sizeof(cmd),
                "/vendor/bin/cuttlefish_sensor_injection rotate %d >/dev/null 2>&1",
                deg);
        }
        system(cmd);
    }
    return NULL;
}

static void enqueue_virtual_accel(int deg, bool ensure_auto_rotate) {
    deg = ((deg % 360) + 360) % 360;
    pthread_mutex_lock(&g_accel_mu);
    g_accel_target_deg = deg;
    g_accel_pending = true;
    if (ensure_auto_rotate) {
        g_accel_force_autorotate = true;
    }
    pthread_cond_signal(&g_accel_cv);
    pthread_mutex_unlock(&g_accel_mu);
}

static ssize_t write_all(int fd, const void *buf, size_t len) {
    const uint8_t *p = (const uint8_t *)buf;
    size_t sent = 0;
    while (sent < len) {
        ssize_t n = send(fd, p + sent, len - sent, MSG_NOSIGNAL);
        if (n < 0) {
            if (errno == EINTR) continue;
            return -1;
        }
        if (n == 0) return -1;
        sent += (size_t)n;
    }
    return (ssize_t)sent;
}

static bool send_str(int fd, const char *s) {
    return write_all(fd, s, strlen(s)) >= 0;
}

static ssize_t read_line(int fd, char *buf, size_t max_len) {
    size_t pos = 0;
    while (pos + 1 < max_len) {
        char c = 0;
        ssize_t n = recv(fd, &c, 1, 0);
        if (n < 0) {
            if (errno == EINTR) continue;
            return -1;
        }
        if (n == 0) return (pos > 0) ? (ssize_t)pos : -1;
        if (c == '\r') continue;
        if (c == '\n') break;
        buf[pos++] = c;
    }
    buf[pos] = '\0';
    return (ssize_t)pos;
}

static int run_and_stream(int sock, const char *cmd) {
    FILE *fp = popen(cmd, "r");
    if (!fp) {
        send_str(sock, "ERR popen failed\n");
        return -1;
    }
    char line[1024];
    while (fgets(line, sizeof(line), fp) != NULL) {
        size_t l = strlen(line);
        while (l > 0 && (line[l - 1] == '\n' || line[l - 1] == '\r')) {
            line[--l] = '\0';
        }
        char out[1100];
        snprintf(out, sizeof(out), "LOG %s\n", line);
        if (!send_str(sock, out)) break;
    }
    int st = pclose(fp);
    if (WIFEXITED(st)) return WEXITSTATUS(st);
    return -1;
}

static int get_adb_running(void) {
    FILE *fp = popen("getprop init.svc.adbd", "r");
    if (!fp) return 0;
    char buf[64] = {0};
    if (fgets(buf, sizeof(buf), fp)) {
        pclose(fp);
        return (strncmp(buf, "running", 7) == 0) ? 1 : 0;
    }
    pclose(fp);
    return 0;
}

static bool is_safe_tmp_path(const char *path) {
    if (strncmp(path, "/data/local/tmp/", 16) != 0) return false;
    if (strstr(path, "..") != NULL) return false;
    for (const char *p = path; *p; p++) {
        if (*p == '\'' || *p == '"' || *p == ';' || *p == '|' || *p == '&' || *p == '$' || *p == '`' || *p == '\n') {
            return false;
        }
    }
    return true;
}

static bool is_safe_name_token(const char *s) {
    if (!s || !*s || strstr(s, "..") != NULL) return false;
    for (const char *p = s; *p; p++) {
        char c = *p;
        if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
              c == '.' || c == '_' || c == '-')) {
            return false;
        }
    }
    return true;
}

static void ensure_parent_dirs(const char *path) {
    char tmp[512];
    snprintf(tmp, sizeof(tmp), "%s", path);
    for (char *p = tmp + 1; *p; p++) {
        if (*p == '/') {
            *p = '\0';
            mkdir(tmp, 0755);
            *p = '/';
        }
    }
}

static void handle_session(int sock) {
    send_str(sock, "HELLO cf-win-ctl 1.1\n");

    char line[1024];
    while (read_line(sock, line, sizeof(line)) >= 0) {
        if (line[0] == '\0') continue;

        if (strcmp(line, "PING") == 0) {
            send_str(sock, "PONG\n");
        } else if (strcmp(line, "ADB_STATUS") == 0) {
            char rep[64];
            snprintf(rep, sizeof(rep), "OK ADB=%d\n", get_adb_running());
            send_str(sock, rep);
        } else if (strncmp(line, "ADB_SET ", 8) == 0) {
            int enable = atoi(line + 8);
            if (enable) {
                system("setprop persist.sys.cfwin.adb 1; setprop service.adb.tcp.port 5555; setprop ctl.start adbd");
            } else {
                system("setprop persist.sys.cfwin.adb 0; setprop service.adb.tcp.port -1; setprop ctl.stop adbd");
            }
            usleep(250000);
            char rep[64];
            snprintf(rep, sizeof(rep), "OK ADB=%d\n", get_adb_running());
            send_str(sock, rep);
        } else if (strncmp(line, "KEY ", 4) == 0) {
            int kc = atoi(line + 4);
            if (kc <= 0 || kc > 512) {
                send_str(sock, "ERR invalid keycode\n");
                continue;
            }
            char cmd[128];
            snprintf(cmd, sizeof(cmd), "input keyevent %d >/dev/null 2>&1 &", kc);
            system(cmd);
            send_str(sock, "OK KEY\n");
        } else if (strncmp(line, "ROTATE ", 7) == 0) {
            int rot = atoi(line + 7);
            if (rot < 0 || rot > 3) {
                send_str(sock, "ERR invalid rotation\n");
                continue;
            }
            enqueue_virtual_accel(rot * 90, true);
            char rep[64];
            snprintf(rep, sizeof(rep), "OK ROTATE=%d\n", rot);
            send_str(sock, rep);
        } else if (strncmp(line, "ACCEL ", 6) == 0) {
            int deg = atoi(line + 6);
            deg = ((deg % 360) + 360) % 360;
            enqueue_virtual_accel(deg, true);
            char rep[64];
            snprintf(rep, sizeof(rep), "OK ACCEL=%d\n", deg);
            send_str(sock, rep);
        } else if (strncmp(line, "DPI ", 4) == 0) {
            int dpi = atoi(line + 4);
            if (dpi < 120 || dpi > 640) {
                send_str(sock, "ERR invalid dpi\n");
                continue;
            }
            char cmd[128];
            snprintf(cmd, sizeof(cmd), "wm density %d >/dev/null 2>&1", dpi);
            system(cmd);
            char rep[64];
            snprintf(rep, sizeof(rep), "OK DPI=%d\n", dpi);
            send_str(sock, rep);
        } else if (strncmp(line, "FPS ", 4) == 0) {
            int fps = atoi(line + 4);
            char cmd[384];
            if (fps <= 0) {
                snprintf(cmd, sizeof(cmd),
                    "settings put system peak_refresh_rate 240; settings put system min_refresh_rate 240; setprop debug.sf.disable_backpressure 1");
            } else {
                snprintf(cmd, sizeof(cmd),
                    "settings put system peak_refresh_rate %d; settings put system min_refresh_rate %d; setprop debug.sf.disable_backpressure 0",
                    fps, fps);
            }
            system(cmd);
            char rep[64];
            snprintf(rep, sizeof(rep), "OK FPS=%d\n", fps);
            send_str(sock, rep);
        } else if (strncmp(line, "VSYNC ", 6) == 0) {
            int on = atoi(line + 6) ? 1 : 0;
            char cmd[256];
            /* Always keep latch_unsignaled=0 so SurfaceFlinger never composites unfinished
               Chrome/app buffers (eliminates scroll jitter & flicker); only toggle backpressure. */
            snprintf(cmd, sizeof(cmd),
                "setprop debug.sf.latch_unsignaled 0; setprop debug.sf.disable_backpressure %d",
                on ? 0 : 1);
            system(cmd);
            char rep[64];
            snprintf(rep, sizeof(rep), "OK VSYNC=%d\n", on);
            send_str(sock, rep);
        } else if (strncmp(line, "UPLOAD ", 7) == 0) {
            char path[512] = {0};
            unsigned long long size = 0;
            if (sscanf(line + 7, "%511s %llu", path, &size) != 2 || !is_safe_tmp_path(path)) {
                send_str(sock, "ERR invalid UPLOAD args\n");
                continue;
            }
            ensure_parent_dirs(path);
            int fd = open(path, O_WRONLY | O_CREAT | O_TRUNC, 0644);
            if (fd < 0) {
                send_str(sock, "ERR open failed\n");
                continue;
            }
            send_str(sock, "READY\n");
            uint8_t buf[65536];
            unsigned long long rem = size;
            bool ok = true;
            while (rem > 0) {
                size_t chunk = (rem > sizeof(buf)) ? sizeof(buf) : (size_t)rem;
                ssize_t n = recv(sock, buf, chunk, 0);
                if (n <= 0) {
                    if (n < 0 && errno == EINTR) continue;
                    ok = false;
                    break;
                }
                ssize_t w = 0;
                while (w < n) {
                    ssize_t r = write(fd, buf + w, (size_t)(n - w));
                    if (r < 0) {
                        if (errno == EINTR) continue;
                        ok = false;
                        break;
                    }
                    w += r;
                }
                if (!ok) break;
                rem -= (unsigned long long)n;
            }
            close(fd);
            if (!ok) {
                unlink(path);
                break;
            }
            char rep[128];
            snprintf(rep, sizeof(rep), "OK UPLOAD %llu\n", size);
            send_str(sock, rep);
        } else if (strncmp(line, "INSTALL_APK ", 12) == 0) {
            const char *path = line + 12;
            if (!is_safe_tmp_path(path)) {
                send_str(sock, "ERR invalid apk path\n");
                continue;
            }
            char cmd[768];
            snprintf(cmd, sizeof(cmd), "pm install -r -g '%s' 2>&1", path);
            int rc = run_and_stream(sock, cmd);
            unlink(path);
            if (rc == 0) send_str(sock, "OK INSTALL_APK\n");
            else send_str(sock, "ERR INSTALL_APK failed\n");
        } else if (strncmp(line, "INSTALL_SPLIT ", 14) == 0) {
            const char *dir = line + 14;
            if (!is_safe_tmp_path(dir)) {
                send_str(sock, "ERR invalid split dir\n");
                continue;
            }
            char cmd[1536];
            snprintf(cmd, sizeof(cmd),
                "D='%s'; "
                "OUT=$(pm install-create -r -g 2>&1); echo \"$OUT\"; "
                "SID=$(echo \"$OUT\" | tr -cd '0-9'); "
                "if [ -z \"$SID\" ]; then rm -rf \"$D\"; exit 1; fi; "
                "IDX=0; "
                "for F in \"$D\"/*.apk; do "
                "  [ -f \"$F\" ] || continue; "
                "  SZ=$(stat -c%%s \"$F\"); "
                "  BN=$(basename \"$F\"); "
                "  echo \"Writing split [$IDX] $BN ($SZ bytes)...\"; "
                "  pm install-write -S \"$SZ\" \"$SID\" \"split_${IDX}_${BN}\" \"$F\" 2>&1 || { pm install-abandon \"$SID\" >/dev/null 2>&1; rm -rf \"$D\"; exit 1; }; "
                "  IDX=$((IDX + 1)); "
                "done; "
                "if [ \"$IDX\" -eq 0 ]; then pm install-abandon \"$SID\" >/dev/null 2>&1; rm -rf \"$D\"; echo 'No APK splits found'; exit 1; fi; "
                "pm install-commit \"$SID\" 2>&1; RC=$?; rm -rf \"$D\"; exit $RC",
                dir);
            int rc = run_and_stream(sock, cmd);
            if (rc == 0) send_str(sock, "OK INSTALL_SPLIT\n");
            else send_str(sock, "ERR INSTALL_SPLIT failed\n");
        } else if (strncmp(line, "INSTALL_OBB ", 12) == 0) {
            char src[512] = {0}, pkg[256] = {0}, fname[256] = {0};
            if (sscanf(line + 12, "%511s %255s %255s", src, pkg, fname) != 3 ||
                !is_safe_tmp_path(src) || !is_safe_name_token(pkg) || !is_safe_name_token(fname)) {
                send_str(sock, "ERR invalid INSTALL_OBB args\n");
                continue;
            }
            char cmd[1280];
            snprintf(cmd, sizeof(cmd),
                "DST=\"/data/media/0/Android/obb/%s\"; "
                "mkdir -p \"$DST\" && mv -f '%s' \"$DST/%s\" && "
                "chown -R 1023:1023 \"/data/media/0/Android/obb/%s\" 2>/dev/null; "
                "chmod 0775 \"$DST\" && chmod 0664 \"$DST/%s\"",
                pkg, src, fname, pkg, fname);
            int rc = run_and_stream(sock, cmd);
            if (rc == 0) send_str(sock, "OK INSTALL_OBB\n");
            else send_str(sock, "ERR INSTALL_OBB failed\n");
        } else if (strncmp(line, "CLEAN_TMP ", 10) == 0) {
            const char *dir = line + 10;
            if (!is_safe_tmp_path(dir)) {
                send_str(sock, "ERR invalid clean path\n");
                continue;
            }
            char cmd[640];
            snprintf(cmd, sizeof(cmd), "rm -rf '%s'", dir);
            system(cmd);
            send_str(sock, "OK CLEAN_TMP\n");
        } else if (strncmp(line, "FLASH_ZIP ", 10) == 0) {
            const char *path = line + 10;
            if (!is_safe_tmp_path(path)) {
                send_str(sock, "ERR invalid zip path\n");
                continue;
            }
            char cmd[768];
            snprintf(cmd, sizeof(cmd), "/system/bin/sh /vendor/bin/cf-flash-zip.sh '%s' 2>&1", path);
            int rc = run_and_stream(sock, cmd);
            unlink(path);
            if (rc == 0) send_str(sock, "OK FLASH_ZIP\n");
            else send_str(sock, "ERR FLASH_ZIP failed\n");
        } else if (strcmp(line, "REBOOT") == 0) {
            send_str(sock, "OK REBOOT\n");
            sync();
            system("setprop sys.powerctl reboot");
            break;
        } else {
            send_str(sock, "ERR unknown command\n");
        }
    }
}

int main(void) {
    signal(SIGPIPE, SIG_IGN);
    pthread_t accel_tid;
    if (pthread_create(&accel_tid, NULL, accel_worker_main, NULL) == 0) {
        pthread_detach(accel_tid);
    }
    while (1) {
        int sock = socket(AF_INET, SOCK_STREAM | SOCK_CLOEXEC, 0);
        if (sock < 0) {
            sleep(2);
            continue;
        }
        int one = 1;
        setsockopt(sock, IPPROTO_TCP, TCP_NODELAY, &one, sizeof(one));

        struct sockaddr_in addr;
        memset(&addr, 0, sizeof(addr));
        addr.sin_family = AF_INET;
        addr.sin_port = htons(HOST_PORT);
        inet_pton(AF_INET, HOST_IP, &addr.sin_addr);

        if (connect(sock, (struct sockaddr *)&addr, sizeof(addr)) == 0) {
            handle_session(sock);
        }
        close(sock);
        sleep(1);
    }
    return 0;
}
