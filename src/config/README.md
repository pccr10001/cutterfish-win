# Configuration Templates (`src/config/`)

Sample runtime configuration files and Android guest system permissions.

- **`vm-settings.example.json`**: Reference `vm-settings.json` for `Android14Win` (`1920x1080`, `320 DPI`, `120 FPS` limit, `VSync: false`, `8 vCPUs`, `9216 MB` RAM, auto GPU selection). Copy to your runtime directory as `vm-settings.json` to customize defaults.
- **`privapp-permissions-gms-extra.xml`**: Android 14 `/product/etc/permissions/` allowlist declaring privileged permissions required by modern Google Mobile Services (including `PROVIDE_DEFAULT_ENABLED_CREDENTIAL_SERVICE` and `PROVIDE_REMOTE_CREDENTIALS` for Android 14 `CredentialManager` / Google Sign-In under `ro.control_privapp_permissions=enforce`).
