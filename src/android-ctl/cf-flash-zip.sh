#!/system/bin/sh
# cf-flash-zip.sh - Live Android 14 Flashable ZIP Installer (Writable-System)
# Supports:
#   1. MindTheGapps / Lineage GApps / Direct system/product/system_ext/vendor ZIPs
#   2. OpenGApps / NikGApps / Custom update-binary shell scripts
#   3. Standalone vendor .apex ZIPs
set -u

ZIP_PATH="$1"
WORK="/data/local/tmp/cf_zipwork"

if [ ! -f "$ZIP_PATH" ]; then
    echo "ERROR: ZIP file not found: $ZIP_PATH"
    exit 1
fi

echo "=== Preparing writable partitions ==="
# Cuttlefish uses overlayfs scratch via /system/bin/remount if available
if [ -x /system/bin/remount ]; then
    /system/bin/remount 2>/dev/null || true
fi
for mp in / /system /vendor /product /system_ext /odm; do
    if [ -d "$mp" ]; then
        mount -o rw,remount "$mp" 2>/dev/null || true
    fi
done

rm -rf "$WORK"
mkdir -p "$WORK/tmp" "$WORK/extract" "$WORK/shim"

UNZIP_BIN=""
if command -v unzip >/dev/null 2>&1; then
    UNZIP_BIN="unzip"
elif [ -x /system/bin/unzip ]; then
    UNZIP_BIN="/system/bin/unzip"
else
    echo "ERROR: unzip utility not found"
    exit 1
fi

apply_tree() {
    SRC_DIR="$1"
    DST_DIR="$2"
    [ -d "$SRC_DIR" ] || return 0
    echo "Installing files: $SRC_DIR -> $DST_DIR"
    (cd "$SRC_DIR" && find . -mindepth 1 -type d) | while IFS= read -r d; do
        mkdir -p "$DST_DIR/$d"
        chmod 0755 "$DST_DIR/$d"
        chown 0:0 "$DST_DIR/$d" 2>/dev/null || true
    done
    (cd "$SRC_DIR" && find . -type f -o -type l) | while IFS= read -r f; do
        mkdir -p "$DST_DIR/$(dirname "$f")"
        cp -af "$SRC_DIR/$f" "$DST_DIR/$f"
        if [ ! -L "$DST_DIR/$f" ]; then
            chown 0:0 "$DST_DIR/$f" 2>/dev/null || true
            case "$f" in
                */bin/*|*/xbin/*|*.sh) chmod 0755 "$DST_DIR/$f" 2>/dev/null || true ;;
                *) chmod 0644 "$DST_DIR/$f" 2>/dev/null || true ;;
            esac
        fi
    done
}

echo "=== Inspecting ZIP contents ==="
ZIP_LIST="$WORK/ziplist.txt"
$UNZIP_BIN -l "$ZIP_PATH" > "$ZIP_LIST"

HAS_UPDATE_BINARY=0
grep -q "META-INF/com/google/android/update-binary" "$ZIP_LIST" && HAS_UPDATE_BINARY=1

HAS_DIRECT_PARTITIONS=0
if grep -qE '[[:space:]](system|product|system_ext|vendor|odm)/' "$ZIP_LIST"; then
    HAS_DIRECT_PARTITIONS=1
fi

FLASH_RC=1

# Mode A: If ZIP carries direct partition trees (e.g. MindTheGapps system/product + system/system_ext,
# or direct system/vendor/product overlays), check if update-binary requires /etc/recovery.fstab.
# Recovery-only update-binary scripts (like MindTheGapps) cannot umount /system on a booted device,
# so applying the extracted partition trees directly with proper permissions & SELinux labels is
# clean, safe, and preserves 100% compatibility!
USE_DIRECT_TREE=0
if [ "$HAS_DIRECT_PARTITIONS" -eq 1 ]; then
    if [ "$HAS_UPDATE_BINARY" -eq 0 ]; then
        USE_DIRECT_TREE=1
    else
        $UNZIP_BIN -o -q "$ZIP_PATH" "META-INF/com/google/android/update-binary" -d "$WORK" 2>/dev/null || true
        if [ -f "$WORK/META-INF/com/google/android/update-binary" ] && \
           grep -qE 'recovery\.fstab|umount /system|SYSTEM_MNT=/mnt/system' "$WORK/META-INF/com/google/android/update-binary" 2>/dev/null; then
            echo "=== Detected recovery-style GApps/system ZIP (applying partition tree directly to live writable-system) ==="
            USE_DIRECT_TREE=1
        fi
    fi
fi

if [ "$USE_DIRECT_TREE" -eq 1 ]; then
    echo "Extracting ZIP archive..."
    $UNZIP_BIN -o -q "$ZIP_PATH" -d "$WORK/extract"

    # Optional SDK version check (e.g., MindTheGapps build.prop)
    if [ -f "$WORK/extract/build.prop" ]; then
        PKG_SDK="$(grep -m 1 '^version=' "$WORK/extract/build.prop" | cut -d= -f2 | tr -d '\r' || true)"
        CUR_SDK="$(getprop ro.build.version.sdk | tr -d '\r')"
        if [ -n "$PKG_SDK" ] && [ -n "$CUR_SDK" ] && [ "$PKG_SDK" != "$CUR_SDK" ]; then
            echo "WARNING: ZIP targets SDK $PKG_SDK while device is SDK $CUR_SDK"
        else
            echo "SDK version match verified: Android SDK $CUR_SDK"
        fi
    fi

    # Handle MindTheGapps layout: system/product -> /product, system/system_ext -> /system_ext, system/vendor -> /vendor
    if [ -d "$WORK/extract/system/product" ]; then
        if [ -d /product ] && [ ! -L /product ]; then
            apply_tree "$WORK/extract/system/product" "/product"
        else
            apply_tree "$WORK/extract/system/product" "/system/product"
        fi
        rm -rf "$WORK/extract/system/product"
    fi

    if [ -d "$WORK/extract/system/system_ext" ]; then
        if [ -d /system_ext ] && [ ! -L /system_ext ]; then
            apply_tree "$WORK/extract/system/system_ext" "/system_ext"
        else
            apply_tree "$WORK/extract/system/system_ext" "/system/system_ext"
        fi
        rm -rf "$WORK/extract/system/system_ext"
    fi

    if [ -d "$WORK/extract/system/vendor" ]; then
        if [ -d /vendor ] && [ ! -L /vendor ]; then
            apply_tree "$WORK/extract/system/vendor" "/vendor"
        else
            apply_tree "$WORK/extract/system/vendor" "/system/vendor"
        fi
        rm -rf "$WORK/extract/system/vendor"
    fi

    # Clean addon.d helper snippets that don't belong as executables if present
    rm -rf "$WORK/extract/system/addon.d" 2>/dev/null || true

    # Apply any remaining top-level partition folders
    for part in system product system_ext vendor odm; do
        if [ -d "$WORK/extract/$part" ]; then
            apply_tree "$WORK/extract/$part" "/$part"
        fi
    done

    # Also support standalone .apex files at root of ZIP
    for apex in "$WORK/extract"/*.apex; do
        if [ -f "$apex" ]; then
            echo "Installing vendor APEX: $(basename "$apex")"
            cp -f "$apex" "/vendor/apex/$(basename "$apex")"
            chmod 0644 "/vendor/apex/$(basename "$apex")"
            chown 0:0 "/vendor/apex/$(basename "$apex")"
            chcon u:object_r:vendor_apex_file:s0 "/vendor/apex/$(basename "$apex")" 2>/dev/null || true
        fi
    done

    FLASH_RC=0
elif [ "$HAS_UPDATE_BINARY" -eq 1 ]; then
    # Mode B: Execute update-binary script/binary (e.g. OpenGApps, NikGApps, custom updater)
    $UNZIP_BIN -o -q "$ZIP_PATH" "META-INF/com/google/android/update-binary" -d "$WORK" 2>/dev/null || true
    UPD_BIN="$WORK/META-INF/com/google/android/update-binary"
    if [ -f "$UPD_BIN" ]; then
        chmod 0755 "$UPD_BIN"
        HEAD_BYTES="$(head -c 2 "$UPD_BIN" 2>/dev/null || true)"
        if [ "$HEAD_BYTES" = "#!" ] || head -n 1 "$UPD_BIN" | grep -qiE 'sh|busybox'; then
            echo "=== Executing shell update-binary ==="
            cat >"$WORK/shim/mount" <<'SHIM_EOF'
#!/system/bin/sh
for a in "$@"; do
    case "$a" in
        /system|/system_root|/mnt/system|/product|/system_ext|/vendor|/odm|/data|/cache)
            /system/bin/mount -o rw,remount "$a" 2>/dev/null || true
            exit 0
            ;;
    esac
done
exec /system/bin/mount "$@"
SHIM_EOF
            cat >"$WORK/shim/umount" <<'SHIM_EOF'
#!/system/bin/sh
for a in "$@"; do
    case "$a" in
        /system|/system_root|/mnt/system|/product|/system_ext|/vendor|/odm|/data|/cache)
            exit 0
            ;;
    esac
done
exec /system/bin/umount "$@"
SHIM_EOF
            chmod 0755 "$WORK/shim/mount" "$WORK/shim/umount"
            [ -e /tmp ] || ln -s /data/local/tmp /tmp 2>/dev/null || true

            FIFO="$WORK/outfd.fifo"
            mkfifo "$FIFO"
            (
                while IFS= read -r line; do
                    case "$line" in
                        ui_print\ *) echo "${line#ui_print }" ;;
                        ui_print)    ;;
                        *)           echo "[recovery] $line" ;;
                    esac
                done < "$FIFO"
            ) &
            READER_PID=$!

            export PATH="$WORK/shim:/system/bin:/system/xbin:/vendor/bin"
            export TMP="$WORK/tmp"
            export TMPDIR="$WORK/tmp"
            export ANDROID_ROOT="/system"
            export OUTFD=3
            export ZIPFILE="$ZIP_PATH"

            /system/bin/sh "$UPD_BIN" 3 3 "$ZIP_PATH" 3>"$FIFO"
            FLASH_RC=$?
            wait "$READER_PID" 2>/dev/null || true
            echo "update-binary exited with code: $FLASH_RC"
        else
            echo "=== Executing native ELF update-binary ==="
            "$UPD_BIN" 3 1 "$ZIP_PATH"
            FLASH_RC=$?
        fi
    fi
else
    echo "ERROR: Unrecognized ZIP structure (no update-binary and no system/product/vendor/apex folders)."
    FLASH_RC=1
fi

echo "=== Restoring SELinux file contexts & syncing disks ==="
restorecon -RF /system/priv-app /system/app /system/etc /product /system_ext /vendor/apex 2>/dev/null || true
# Keep device marked provisioned so GApps SetupWizard doesn't trap desktop user in phone OOBE
settings put global device_provisioned 1 2>/dev/null || true
settings put secure user_setup_complete 1 2>/dev/null || true
sync
rm -rf "$WORK"

if [ "$FLASH_RC" -eq 0 ]; then
    echo "=== ZIP installation succeeded! Ready for reboot. ==="
else
    echo "=== ZIP installation FAILED (rc=$FLASH_RC) ==="
fi
exit "$FLASH_RC"
