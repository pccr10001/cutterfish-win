#!/system/bin/sh
# fix-gapps-credman.sh - Fix Android 14 Google Sign-In (CredentialManager) after MindTheGapps + Play Store GMS update
#
# Why this is needed:
#   MindTheGapps 14 preinstalls an older /product/priv-app/GmsCore/GmsCore.apk (v22.x)
#   that does not declare Android 14's PROVIDE_DEFAULT_ENABLED_CREDENTIAL_SERVICE.
#   Even after Play Store updates GMS in /data/app to v26.x+, Android 14 PermissionManager
#   refuses to grant newly requested signature|privileged permissions to UPDATED_SYSTEM_APP
#   overlays unless declared by the preinstalled /product/priv-app APK.
#
# Usage (from Windows host after Play Store has updated Google Play Services once):
#   adb root
#   adb remount
#   adb push src/config/privapp-permissions-gms-extra.xml /product/etc/permissions/privapp-permissions-gms-extra.xml
#   adb push src/scripts/fix-gapps-credman.sh /data/local/tmp/fix-gapps-credman.sh
#   adb shell "sh /data/local/tmp/fix-gapps-credman.sh && rm -f /data/local/tmp/fix-gapps-credman.sh"
#   adb reboot
set -eu

if [ -x /system/bin/remount ]; then
    /system/bin/remount 2>/dev/null || true
fi
mount -o rw,remount /product 2>/dev/null || true

if [ -f /product/etc/permissions/privapp-permissions-gms-extra.xml ]; then
    chmod 0644 /product/etc/permissions/privapp-permissions-gms-extra.xml
    chown 0:0 /product/etc/permissions/privapp-permissions-gms-extra.xml
    restorecon /product/etc/permissions/privapp-permissions-gms-extra.xml 2>/dev/null || true
else
    echo "WARNING: /product/etc/permissions/privapp-permissions-gms-extra.xml is missing!"
    echo "Push src/config/privapp-permissions-gms-extra.xml first (or flash cuttlefish-win-guest-flashable.zip)."
    exit 1
fi

GMS_BASE="$(pm path com.google.android.gms 2>/dev/null | head -n 1 | cut -d: -f2 | tr -d '\r')"
if [ -z "$GMS_BASE" ]; then
    echo "ERROR: com.google.android.gms is not installed. Flash MindTheGapps 14.0.0 x86_64 first."
    exit 1
fi

case "$GMS_BASE" in
    /data/app/*)
        GMS_DIR="$(dirname "$GMS_BASE")"
        if [ -f /product/priv-app/GmsCore/base.apk ] && cmp -s "$GMS_DIR/base.apk" /product/priv-app/GmsCore/base.apk 2>/dev/null; then
            echo "GmsCore in /product/priv-app/GmsCore already matches Play Store version ($GMS_DIR)."
        else
            echo "Promoting Play Store updated GmsCore from: $GMS_DIR"
            mkdir -p /product/priv-app/GmsCore.new
            cp -f "$GMS_DIR"/*.apk /product/priv-app/GmsCore.new/
            chmod 0755 /product/priv-app/GmsCore.new
            chmod 0644 /product/priv-app/GmsCore.new/*.apk
            chown 0:0 /product/priv-app/GmsCore.new /product/priv-app/GmsCore.new/*.apk
            rm -rf /product/priv-app/GmsCore.old
            if [ -d /product/priv-app/GmsCore ]; then
                mv /product/priv-app/GmsCore /product/priv-app/GmsCore.old
            fi
            mv /product/priv-app/GmsCore.new /product/priv-app/GmsCore
            rm -rf /product/priv-app/GmsCore.old
            restorecon -RF /product/priv-app/GmsCore 2>/dev/null || true
            ls -lh /product/priv-app/GmsCore/
        fi
        ;;
    /product/*)
        echo "GmsCore is already promoted under /product/priv-app/GmsCore."
        ;;
    *)
        echo "Unexpected GmsCore path: $GMS_BASE"
        exit 1
        ;;
esac

settings put secure credential_service com.google.android.gms/.auth.api.credentials.credman.service.PasswordAndPasskeyService
settings put secure credential_service_primary com.google.android.gms/.auth.api.credentials.credman.service.PasswordAndPasskeyService
settings put secure autofill_service com.google.android.gms/.autofill.service.AutofillService
sync

echo "Done! Reboot Android 14 to activate CredentialManager Google Sign-In."
