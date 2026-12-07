#!/system/bin/sh
# META-INF/com/google/android/update-binary
# Cuttlefish Android 14 (Windows AEHD + gfxstream) First-Party Guest Flashable Package
#
# Compatible with:
#   1. Android14Win "安裝套件" / drag-and-drop (/vendor/bin/cf-flash-zip.sh)
#   2. First-time ADB bootstrap (scripts/flash-guest-via-adb.ps1)
#   3. Standard Android recovery update-binary ABI: <api_ver> <outfd> <zipfile>
#
# Safety guarantees:
#   - Atomic (.new -> chmod/chown/chcon -> mv -f) replacement for all binaries & .so files
#     to avoid ETXTBSY (cf-win-ctl) and SIGBUS (SurfaceFlinger mmap'd ANGLE / asg_shim).
#   - Idempotent asg_shim install: backs up stock libOpenglSystemCommon.so to
#     libOpenglSystemCommon_real.so ONLY when _real.so does not yet exist and the current
#     library is not already the shim.
set -u

API_VER="${1:-3}"
OUTFD="${2:-1}"
ZIPFILE="${3:-}"

ui_print() {
    if [ -n "$OUTFD" ] && [ "$OUTFD" != "1" ] && [ -e "/proc/self/fd/$OUTFD" ]; then
        printf 'ui_print %s\nui_print\n' "$1" >> "/proc/self/fd/$OUTFD" 2>/dev/null || echo "$1"
    else
        echo "$1"
    fi
}

fail() {
    ui_print "ERROR: $1"
    exit 1
}

[ -n "$ZIPFILE" ] && [ -f "$ZIPFILE" ] || fail "ZIP archive not found: $ZIPFILE"

UNZIP_BIN=""
if command -v unzip >/dev/null 2>&1; then
    UNZIP_BIN="unzip"
elif [ -x /system/bin/unzip ]; then
    UNZIP_BIN="/system/bin/unzip"
else
    fail "unzip utility not found on device"
fi

WORK="${TMPDIR:-/data/local/tmp}/cf_guest_flash_$$"
STAGE="$WORK/payload"
rm -rf "$WORK"
mkdir -p "$WORK" || fail "Failed to create temp directory: $WORK"

cleanup() {
    rm -rf "$WORK"
}
trap cleanup EXIT

ui_print "========================================================"
ui_print " Cuttlefish Android 14 Windows Guest Overlay Installer"
ui_print "========================================================"

# 1. Ensure writable overlayfs partitions
ui_print "[1/7] Mounting writable partitions..."
if [ -x /system/bin/remount ]; then
    /system/bin/remount >/dev/null 2>&1 || true
fi
for mp in / /system /vendor /product /system_ext /odm; do
    if [ -d "$mp" ]; then
        mount -o rw,remount "$mp" 2>/dev/null || true
    fi
done

# 2. Extract payload from ZIP
ui_print "[2/7] Extracting payload from archive..."
$UNZIP_BIN -o -q "$ZIPFILE" "payload/*" -d "$WORK" || fail "Failed to extract payload/"
[ -d "$STAGE" ] || fail "Archive missing payload/ directory"

# Atomic file install helper: install_atomic <src> <dst> <mode> <owner> <selinux_ctx_or_restorecon>
install_atomic() {
    SRC="$1"
    DST="$2"
    MODE="$3"
    OWNER="$4"
    CTX="$5"
    [ -f "$SRC" ] || fail "Missing payload file: $SRC"
    mkdir -p "$(dirname "$DST")" || fail "Cannot create directory for $DST"
    TMP_DST="${DST}.cfnew.$$"
    cp -f "$SRC" "$TMP_DST" || fail "Failed to copy $SRC -> $TMP_DST"
    chmod "$MODE" "$TMP_DST" || fail "chmod $MODE failed on $TMP_DST"
    chown "$OWNER" "$TMP_DST" 2>/dev/null || true
    if [ "$CTX" != "restorecon" ] && [ -n "$CTX" ]; then
        chcon "$CTX" "$TMP_DST" 2>/dev/null || true
    fi
    mv -f "$TMP_DST" "$DST" || fail "Atomic mv failed for $DST"
    if [ "$CTX" = "restorecon" ]; then
        restorecon "$DST" 2>/dev/null || true
    fi
}

# 3. Control bridge (cf-win-ctl), ZIP flasher (cf-flash-zip.sh), perf tuning & touchscreen IDC
ui_print "[3/7] Installing cf-win-ctl, cf-flash-zip.sh, init configs & touchscreen IDC..."
mkdir -p /system/xbin /system/etc/init /vendor/bin /vendor/usr/idc /system/usr/idc
chmod 0755 /system/xbin /vendor/bin 2>/dev/null || true

install_atomic "$STAGE/system/xbin/cf-win-ctl" "/system/xbin/cf-win-ctl" 0755 "0:2000" "u:object_r:su_exec:s0"
install_atomic "$STAGE/system/etc/init/cf-win-ctl.rc" "/system/etc/init/cf-win-ctl.rc" 0644 "0:0" "restorecon"
install_atomic "$STAGE/system/etc/init/cf-perf.rc" "/system/etc/init/cf-perf.rc" 0644 "0:0" "restorecon"
install_atomic "$STAGE/vendor/bin/cf-flash-zip.sh" "/vendor/bin/cf-flash-zip.sh" 0755 "0:2000" "restorecon"

IDC_SRC="$STAGE/system/usr/idc/Crosvm_Virtio_Multitouch_Touchscreen_0.idc"
install_atomic "$IDC_SRC" "/vendor/usr/idc/Crosvm_Virtio_Multitouch_Touchscreen_0.idc" 0644 "0:0" "restorecon"
install_atomic "$IDC_SRC" "/system/usr/idc/Crosvm_Virtio_Multitouch_Touchscreen_0.idc" 0644 "0:0" "restorecon"
if [ -f /vendor/apex/com.google.cf.input.config.apex ]; then
    rm -f /vendor/apex/com.google.cf.input.config.apex
    ui_print "  Removed conflicting /vendor/apex/com.google.cf.input.config.apex"
fi

# 4. Safe, idempotent asg_shim (libOpenglSystemCommon.so)
ui_print "[4/7] Installing asg_shim (AddressSpaceStream fast-path)..."
SHIM_SRC="$STAGE/vendor/lib64/libOpenglSystemCommon_shim.so"
REAL_LIB="/vendor/lib64/libOpenglSystemCommon_real.so"
LIVE_LIB="/vendor/lib64/libOpenglSystemCommon.so"

if [ -f "$SHIM_SRC" ]; then
    if [ ! -f "$REAL_LIB" ]; then
        if [ -f "$LIVE_LIB" ]; then
            if grep -q "libOpenglSystemCommon_real.so" "$LIVE_LIB" 2>/dev/null; then
                ui_print "  WARNING: $LIVE_LIB already references _real.so while $REAL_LIB is missing; skipping shim install to prevent dlopen loop!"
            else
                cp -a "$LIVE_LIB" "${REAL_LIB}.cfnew.$$" || fail "Failed to back up stock libOpenglSystemCommon.so"
                chmod 0644 "${REAL_LIB}.cfnew.$$"
                chown 0:0 "${REAL_LIB}.cfnew.$$" 2>/dev/null || true
                chcon u:object_r:same_process_hal_file:s0 "${REAL_LIB}.cfnew.$$" 2>/dev/null || true
                mv -f "${REAL_LIB}.cfnew.$$" "$REAL_LIB" || fail "Failed to finalize $REAL_LIB"
                ui_print "  Backed up stock library -> $REAL_LIB"
                install_atomic "$SHIM_SRC" "$LIVE_LIB" 0644 "0:0" "u:object_r:same_process_hal_file:s0"
                ui_print "  Installed asg_shim -> $LIVE_LIB"
            fi
        else
            ui_print "  WARNING: $LIVE_LIB not found; skipping asg_shim"
        fi
    else
        install_atomic "$SHIM_SRC" "$LIVE_LIB" 0644 "0:0" "u:object_r:same_process_hal_file:s0"
        ui_print "  Updated asg_shim -> $LIVE_LIB (preserved existing $REAL_LIB)"
    fi
fi

# 5. Android 17 ANGLE (64-bit + 32-bit) + Vulkan 1.3 / OpenGL ES 3.2 AEP permissions
ui_print "[5/7] Installing Android 17 ANGLE (x86_64 + x86) & Vulkan/AEP feature XMLs..."
for so in libEGL_angle.so libGLESv1_CM_angle.so libGLESv2_angle.so; do
    if [ -f "$STAGE/vendor/lib64/egl/$so" ]; then
        install_atomic "$STAGE/vendor/lib64/egl/$so" "/vendor/lib64/egl/$so" 0644 "0:0" "u:object_r:same_process_hal_file:s0"
    fi
    if [ -f "$STAGE/vendor/lib/egl/$so" ]; then
        install_atomic "$STAGE/vendor/lib/egl/$so" "/vendor/lib/egl/$so" 0644 "0:0" "u:object_r:same_process_hal_file:s0"
    fi
done

# Ensure guest vulkan.ranchu.so stays enabled for ANGLE-over-Vulkan
if [ -f /vendor/lib64/hw/vulkan.ranchu.so.disabled ] && [ ! -f /vendor/lib64/hw/vulkan.ranchu.so ]; then
    mv -f /vendor/lib64/hw/vulkan.ranchu.so.disabled /vendor/lib64/hw/vulkan.ranchu.so
fi
if [ -f /vendor/lib/hw/vulkan.ranchu.so.disabled ] && [ ! -f /vendor/lib/hw/vulkan.ranchu.so ]; then
    mv -f /vendor/lib/hw/vulkan.ranchu.so.disabled /vendor/lib/hw/vulkan.ranchu.so
fi

install_atomic "$STAGE/vendor/etc/permissions/android.hardware.opengles.aep.xml" \
    "/vendor/etc/permissions/android.hardware.opengles.aep.xml" 0644 "0:0" "restorecon"
install_atomic "$STAGE/vendor/etc/permissions/android.hardware.vulkan.rtx.xml" \
    "/vendor/etc/permissions/android.hardware.vulkan.rtx.xml" 0644 "0:0" "restorecon"

# 6. GApps fixes (Android 14 CredentialManager privapp permissions + optional GMS promotion)
ui_print "[6/7] Installing GApps Android 14 CredentialManager permissions & VM settings..."
install_atomic "$STAGE/product/etc/permissions/privapp-permissions-gms-extra.xml" \
    "/product/etc/permissions/privapp-permissions-gms-extra.xml" 0644 "0:0" "restorecon"

PM_ALIVE=0
if command -v pm >/dev/null 2>&1 && pm path android >/dev/null 2>&1; then
    PM_ALIVE=1
fi

if [ "$PM_ALIVE" -eq 1 ]; then
    GMS_BASE="$(pm path com.google.android.gms 2>/dev/null | head -n 1 | cut -d: -f2 | tr -d '\r')"
    case "$GMS_BASE" in
        /data/app/*)
            GMS_DIR="$(dirname "$GMS_BASE")"
            if [ -d "$GMS_DIR" ]; then
                if [ -f /product/priv-app/GmsCore/base.apk ] && cmp -s "$GMS_DIR/base.apk" /product/priv-app/GmsCore/base.apk 2>/dev/null; then
                    ui_print "  GmsCore in /product/priv-app/GmsCore already matches Play Store version."
                else
                    NEED_KB="$(du -sk "$GMS_DIR" 2>/dev/null | { read -r sz _ && echo "$sz"; })"
                    AVAIL_KB="$(df -Pk /product 2>/dev/null | tail -n 1 | { read -r _ _ _ av _ && echo "$av"; })"
                    NEED_KB="${NEED_KB:-0}"
                    AVAIL_KB="${AVAIL_KB:-0}"
                    if [ "$NEED_KB" -gt 0 ] && [ "$AVAIL_KB" -gt $((NEED_KB + 32768)) ]; then
                        ui_print "  Promoting updated Play Store GmsCore from $GMS_DIR -> /product/priv-app/GmsCore..."
                        mkdir -p /product/priv-app/GmsCore.cfnew
                        if cp -f "$GMS_DIR"/*.apk /product/priv-app/GmsCore.cfnew/; then
                            chmod 0755 /product/priv-app/GmsCore.cfnew
                            chmod 0644 /product/priv-app/GmsCore.cfnew/*.apk
                            chown 0:0 /product/priv-app/GmsCore.cfnew /product/priv-app/GmsCore.cfnew/*.apk 2>/dev/null || true
                            rm -rf /product/priv-app/GmsCore.cfold
                            if [ -d /product/priv-app/GmsCore ]; then
                                mv /product/priv-app/GmsCore /product/priv-app/GmsCore.cfold
                            fi
                            mv /product/priv-app/GmsCore.cfnew /product/priv-app/GmsCore
                            rm -rf /product/priv-app/GmsCore.cfold
                            restorecon -RF /product/priv-app/GmsCore 2>/dev/null || true
                            ui_print "  GmsCore promoted cleanly (fixes Android 14 Google Sign-In / CredentialManager)!"
                        else
                            rm -rf /product/priv-app/GmsCore.cfnew
                            ui_print "  WARNING: Failed to copy updated GmsCore APKs; kept existing /product/priv-app/GmsCore."
                        fi
                    else
                        ui_print "  Note: Skipping automatic GmsCore promotion (need ${NEED_KB}KB, /product free ${AVAIL_KB}KB)."
                    fi
                fi
            fi
            ;;
        /product/*)
            ui_print "  GmsCore already active in /product/priv-app/GmsCore."
            ;;
        *)
            ui_print "  GmsCore not installed yet (privapp-permissions-gms-extra.xml pre-staged for MindTheGapps)."
            ;;
    esac

    if [ -n "$GMS_BASE" ]; then
        settings put secure credential_service com.google.android.gms/.auth.api.credentials.credman.service.PasswordAndPasskeyService 2>/dev/null || true
        settings put secure credential_service_primary com.google.android.gms/.auth.api.credentials.credman.service.PasswordAndPasskeyService 2>/dev/null || true
        settings put secure autofill_service com.google.android.gms/.autofill.service.AutofillService 2>/dev/null || true
    fi
fi

# 7. HostImeBridge.apk (Host CJK IME + Bidirectional Clipboard + Rotation reporter)
ui_print "[7/7] Installing HostImeBridge.apk & desktop VM defaults..."
IME_APK="$STAGE/apk/HostImeBridge.apk"
if [ -f "$IME_APK" ]; then
    if [ "$PM_ALIVE" -eq 1 ]; then
        if pm install -r -g "$IME_APK" >/dev/null 2>&1; then
            ui_print "  Installed HostImeBridge.apk via PackageManager"
            ime enable com.cfwin.hostime/.HostImeService >/dev/null 2>&1 || true
            ime set com.cfwin.hostime/.HostImeService >/dev/null 2>&1 || true
        else
            ui_print "  pm install returned non-zero; staging into /system/app/HostImeBridge/"
            mkdir -p /system/app/HostImeBridge
            chmod 0755 /system/app/HostImeBridge
            chown 0:0 /system/app/HostImeBridge 2>/dev/null || true
            install_atomic "$IME_APK" "/system/app/HostImeBridge/HostImeBridge.apk" 0644 "0:0" "restorecon"
        fi
    else
        mkdir -p /system/app/HostImeBridge
        chmod 0755 /system/app/HostImeBridge
        chown 0:0 /system/app/HostImeBridge 2>/dev/null || true
        install_atomic "$IME_APK" "/system/app/HostImeBridge/HostImeBridge.apk" 0644 "0:0" "restorecon"
        ui_print "  Staged HostImeBridge.apk into /system/app/HostImeBridge/ (offline mode)"
    fi
fi

if [ "$PM_ALIVE" -eq 1 ]; then
    locksettings set-disabled true 2>/dev/null || true
    settings put system screen_off_timeout 2147483647 2>/dev/null || true
    settings put global stay_on_while_plugged_in 7 2>/dev/null || true
    settings put global cached_apps_freezer disabled 2>/dev/null || true
    device_config put activity_manager_native_boot use_freezer false 2>/dev/null || true
    settings put secure show_ime_with_hard_keyboard 0 2>/dev/null || true
    settings put global device_provisioned 1 2>/dev/null || true
    settings put secure user_setup_complete 1 2>/dev/null || true
fi

sync
ui_print "========================================================"
ui_print " Cuttlefish Guest Overlay installed! Reboot to activate."
ui_print "========================================================"
exit 0
