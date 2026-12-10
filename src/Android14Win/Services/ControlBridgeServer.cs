using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Android14Win.Services;

/// <summary>
/// Local TCP server on 127.0.0.1:27184 accepting outbound connections from
/// /system/xbin/cf-win-ctl (root) inside Cuttlefish Android 14 (10.0.2.2:27184).
/// Powers true reversible ADB ON/OFF toggle, Back/Home/Recents/Volume/Rotate keys,
/// APK installation, and Flashable ZIP (MindTheGapps / OpenGApps / overlay ZIP) flashing + auto-reboot.
/// Works completely independently of ADB status.
/// </summary>
public sealed class ControlBridgeServer : IDisposable
{
    public const int Port = 27184;

    // Android KeyEvent keycodes
    public const int KeyHome = 3;
    public const int KeyBack = 4;
    public const int KeyVolumeUp = 24;
    public const int KeyVolumeDown = 25;
    public const int KeyPower = 26;
    public const int KeyAppSwitch = 187;

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _cmdLock = new(1, 1);
    private TcpClient? _client;
    private NetworkStream? _stream;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private bool _disposed;

    public bool IsConnected => _client is { Connected: true } && _writer != null;
    public event Action<bool>? ConnectionChanged;

    public string AdbExePath { get; }
    public string AdbSerial { get; }

    public ControlBridgeServer(string adbExePath, string adbSerial = "127.0.0.1:15555")
    {
        AdbExePath = adbExePath;
        AdbSerial = adbSerial;
        _listener = new TcpListener(IPAddress.Loopback, Port);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start();
        _ = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                client.NoDelay = true;
                var stream = client.GetStream();
                var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                var writer = new StreamWriter(stream, new UTF8Encoding(false), bufferSize: 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };

                var hello = await reader.ReadLineAsync(_cts.Token);
                if (hello != null && hello.StartsWith("HELLO ", StringComparison.Ordinal))
                {
                    await _cmdLock.WaitAsync(_cts.Token);
                    try
                    {
                        CloseClientLocked();
                        _client = client;
                        _stream = stream;
                        _reader = reader;
                        _writer = writer;
                    }
                    finally { _cmdLock.Release(); }
                    ConnectionChanged?.Invoke(true);
                }
                else
                {
                    client.Close();
                }
            }
            catch (OperationCanceledException) { break; }
            catch { await Task.Delay(300); }
        }
    }

    private void CloseClientLocked()
    {
        try { _writer?.Dispose(); } catch { }
        try { _reader?.Dispose(); } catch { }
        try { _stream?.Dispose(); } catch { }
        try { _client?.Close(); } catch { }
        _writer = null;
        _reader = null;
        _stream = null;
        _client = null;
    }

    public async Task<bool> SendKeyAsync(int keyCode)
    {
        await _cmdLock.WaitAsync();
        try
        {
            if (_writer == null || _reader == null) return false;
            await _writer.WriteLineAsync($"KEY {keyCode}");
            var line = await _reader.ReadLineAsync();
            if (line == null) { CloseClientLocked(); ConnectionChanged?.Invoke(false); return false; }
            return line.StartsWith("OK", StringComparison.Ordinal);
        }
        catch
        {
            CloseClientLocked();
            ConnectionChanged?.Invoke(false);
            return false;
        }
        finally { _cmdLock.Release(); }
    }

    public async Task<bool> SetRotationAsync(int rotation)
    {
        rotation = ((rotation % 4) + 4) % 4;
        return await SendSimpleCommandAsync($"ROTATE {rotation}");
    }

    public async Task<bool> SetAccelerometerRotationAsync(int degrees)
    {
        int deg = ((degrees % 360) + 360) % 360;
        return await SendSimpleCommandAsync($"ACCEL {deg}");
    }

    public Task<bool> SetDpiAsync(int dpi) =>
        SendSimpleCommandAsync($"DPI {Math.Clamp(dpi, 120, 640)}");

    public Task<bool> SetFpsAsync(int fpsLimit) =>
        SendSimpleCommandAsync($"FPS {fpsLimit}");

    public Task<bool> SetVsyncAsync(bool vsync) =>
        SendSimpleCommandAsync($"VSYNC {(vsync ? 1 : 0)}");

    private async Task<bool> SendSimpleCommandAsync(string cmd)
    {
        await _cmdLock.WaitAsync();
        try
        {
            if (_writer == null || _reader == null) return false;
            await _writer.WriteLineAsync(cmd);
            var line = await _reader.ReadLineAsync();
            if (line == null) { CloseClientLocked(); ConnectionChanged?.Invoke(false); return false; }
            return line.StartsWith("OK", StringComparison.Ordinal);
        }
        catch
        {
            CloseClientLocked();
            ConnectionChanged?.Invoke(false);
            return false;
        }
        finally { _cmdLock.Release(); }
    }

    public async Task<bool?> GetAdbStatusAsync()
    {
        await _cmdLock.WaitAsync();
        try
        {
            if (_writer == null || _reader == null) return null;
            await _writer.WriteLineAsync("ADB_STATUS");
            var line = await _reader.ReadLineAsync();
            if (line == null) { CloseClientLocked(); ConnectionChanged?.Invoke(false); return null; }
            if (line.Contains("ADB=1", StringComparison.Ordinal)) return true;
            if (line.Contains("ADB=0", StringComparison.Ordinal)) return false;
            return null;
        }
        catch
        {
            CloseClientLocked();
            ConnectionChanged?.Invoke(false);
            return null;
        }
        finally { _cmdLock.Release(); }
    }

    public async Task<(bool Ok, bool AdbEnabled, string Message)> SetAdbEnabledAsync(bool enable)
    {
        await _cmdLock.WaitAsync();
        try
        {
            if (_writer == null || _reader == null)
            {
                return (false, enable, "Android control channel is not connected. Wait for Android to boot.");
            }
            await _writer.WriteLineAsync($"ADB_SET {(enable ? 1 : 0)}");
            var line = await _reader.ReadLineAsync();
            if (line == null)
            {
                CloseClientLocked();
                ConnectionChanged?.Invoke(false);
                return (false, enable, "Android control channel disconnected.");
            }
            bool nowOn = line.Contains("ADB=1", StringComparison.Ordinal);
            return (true, nowOn, nowOn ? $"ADB enabled ({AdbSerial})" : "ADB disabled");
        }
        catch (Exception ex)
        {
            CloseClientLocked();
            ConnectionChanged?.Invoke(false);
            return (false, enable, ex.Message);
        }
        finally { _cmdLock.Release(); }
    }

    private async Task<bool> UploadFileLockedAsync(string localPath, string remotePath, Action<double>? onProgress, Action<string>? onLog)
    {
        if (_writer == null || _reader == null || _stream == null) return false;
        var fi = new FileInfo(localPath);
        if (!fi.Exists) { onLog?.Invoke($"File not found: {localPath}"); return false; }

        onLog?.Invoke($"Uploading {fi.Name} ({fi.Length / 1048576.0:F2} MB) to Android...");
        await _writer.WriteLineAsync($"UPLOAD {remotePath} {fi.Length}");
        var ready = await _reader.ReadLineAsync();
        if (ready != "READY")
        {
            onLog?.Invoke($"Could not start upload: {ready}");
            return false;
        }

        byte[] buf = new byte[65536];
        long sent = 0;
        await using (var fs = File.OpenRead(localPath))
        {
            int n;
            while ((n = await fs.ReadAsync(buf)) > 0)
            {
                await _stream.WriteAsync(buf.AsMemory(0, n));
                sent += n;
                onProgress?.Invoke(fi.Length > 0 ? (double)sent / fi.Length : 1.0);
            }
        }
        await _stream.FlushAsync();

        var done = await _reader.ReadLineAsync();
        if (done == null || !done.StartsWith("OK UPLOAD", StringComparison.Ordinal))
        {
            onLog?.Invoke($"Upload failed: {done}");
            return false;
        }
        onLog?.Invoke("Upload complete.");
        return true;
    }

    public async Task<bool> InstallApkAsync(string localApkPath, Action<string> onLog, Action<double>? onProgress = null)
    {
        if (IsConnected)
        {
            await _cmdLock.WaitAsync();
            try
            {
                if (_writer != null && _reader != null)
                {
                    string remote = "/data/local/tmp/cf_install.apk";
                    if (!await UploadFileLockedAsync(localApkPath, remote, onProgress, onLog))
                        return false;

                    onLog("Running pm install -r -g ...");
                    await _writer.WriteLineAsync($"INSTALL_APK {remote}");
                    while (true)
                    {
                        var line = await _reader.ReadLineAsync();
                        if (line == null) { CloseClientLocked(); ConnectionChanged?.Invoke(false); return false; }
                        if (line.StartsWith("LOG ", StringComparison.Ordinal))
                        {
                            onLog(line[4..]);
                        }
                        else if (line.StartsWith("OK ", StringComparison.Ordinal))
                        {
                            onLog("APK installed.");
                            return true;
                        }
                        else
                        {
                            onLog($"APK installation failed: {line}");
                            return false;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                onLog($"Control channel installation failed: {ex.Message}");
                CloseClientLocked();
                ConnectionChanged?.Invoke(false);
                return false;
            }
            finally { _cmdLock.Release(); }
        }

        onLog("Installing APK via ADB...");
        await RunAdbAsync($"connect {AdbSerial}", _ => { });
        return await RunAdbAsync($"-s {AdbSerial} install -r -g \"{localApkPath}\"", onLog);
    }

    public enum ZipPackageKind
    {
        FlashableSystemZip,
        ApkBundle,
    }

    public static ZipPackageKind ClassifyZipArchive(string zipPath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            bool hasFlashableMarker = false;
            bool hasApk = false;
            foreach (var entry in archive.Entries)
            {
                string full = entry.FullName.Replace('\\', '/');
                if (full.StartsWith("META-INF/com/google/android/update-binary", StringComparison.OrdinalIgnoreCase) ||
                    full.StartsWith("META-INF/com/google/android/updater-script", StringComparison.OrdinalIgnoreCase) ||
                    full.StartsWith("system/", StringComparison.OrdinalIgnoreCase) ||
                    full.StartsWith("vendor/", StringComparison.OrdinalIgnoreCase) ||
                    full.StartsWith("product/", StringComparison.OrdinalIgnoreCase) ||
                    full.StartsWith("system_ext/", StringComparison.OrdinalIgnoreCase))
                {
                    hasFlashableMarker = true;
                }
                if (full.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) && entry.Length > 0)
                {
                    hasApk = true;
                }
            }
            if (hasApk && !hasFlashableMarker)
                return ZipPackageKind.ApkBundle;
        }
        catch { }
        return ZipPackageKind.FlashableSystemZip;
    }

    private static string? DetectAbiToken(string fileNameWithoutExt)
    {
        string lower = fileNameWithoutExt.ToLowerInvariant();
        if (Regex.IsMatch(lower, @"(^|[._\-])x86[_-]64($|[._\-])")) return "x86_64";
        if (Regex.IsMatch(lower, @"(^|[._\-])arm64[_-]v8a($|[._\-])")) return "arm64_v8a";
        if (Regex.IsMatch(lower, @"(^|[._\-])armeabi[_-]v7a($|[._\-])")) return "armeabi_v7a";
        if (Regex.IsMatch(lower, @"(^|[._\-])armeabi($|[._\-])")) return "armeabi";
        if (Regex.IsMatch(lower, @"(^|[._\-])x86($|[._\-])")) return "x86";
        return null;
    }

    private static int? DetectDpiValue(string fileNameWithoutExt)
    {
        string lower = fileNameWithoutExt.ToLowerInvariant();
        if (Regex.IsMatch(lower, @"(^|[._\-])xxxhdpi($|[._\-])")) return 640;
        if (Regex.IsMatch(lower, @"(^|[._\-])xxhdpi($|[._\-])")) return 480;
        if (Regex.IsMatch(lower, @"(^|[._\-])xhdpi($|[._\-])")) return 320;
        if (Regex.IsMatch(lower, @"(^|[._\-])hdpi($|[._\-])")) return 240;
        if (Regex.IsMatch(lower, @"(^|[._\-])tvdpi($|[._\-])")) return 213;
        if (Regex.IsMatch(lower, @"(^|[._\-])mdpi($|[._\-])")) return 160;
        if (Regex.IsMatch(lower, @"(^|[._\-])ldpi($|[._\-])")) return 120;
        return null;
    }

    private static int AbiPriority(string abi) => abi switch
    {
        "x86_64" => 0,
        "arm64_v8a" => 1,
        "x86" => 2,
        "armeabi_v7a" => 3,
        "armeabi" => 4,
        _ => 99,
    };

    private static string GetSplitGroupPrefix(string fileNameWithoutExt, string tokenPattern)
    {
        string lower = fileNameWithoutExt.ToLowerInvariant();
        return Regex.Replace(lower, tokenPattern, "$1", RegexOptions.IgnoreCase);
    }

    private static List<ZipArchiveEntry> SelectCompatibleSplitApks(
        List<ZipArchiveEntry> allApks, int deviceDpi, Action<string> onLog)
    {
        var abiGroups = new Dictionary<string, List<(ZipArchiveEntry Entry, string Abi)>>();
        var dpiGroups = new Dictionary<string, List<(ZipArchiveEntry Entry, int Dpi)>>();
        var keep = new HashSet<ZipArchiveEntry>();

        foreach (var entry in allApks)
        {
            string baseName = Path.GetFileNameWithoutExtension(entry.Name);
            string? abi = DetectAbiToken(baseName);
            int? dpi = DetectDpiValue(baseName);

            if (abi != null)
            {
                string group = GetSplitGroupPrefix(baseName, @"(^|[._\-])(x86[_-]64|arm64[_-]v8a|armeabi[_-]v7a|armeabi|x86)($|[._\-])");
                if (!abiGroups.TryGetValue(group, out var list)) abiGroups[group] = list = new();
                list.Add((entry, abi));
            }
            else if (dpi.HasValue)
            {
                string group = GetSplitGroupPrefix(baseName, @"(^|[._\-])(xxxhdpi|xxhdpi|xhdpi|hdpi|tvdpi|mdpi|ldpi)($|[._\-])");
                if (!dpiGroups.TryGetValue(group, out var list)) dpiGroups[group] = list = new();
                list.Add((entry, dpi.Value));
            }
            else
            {
                keep.Add(entry);
            }
        }

        foreach (var (_, list) in abiGroups)
        {
            var chosen = list.OrderBy(x => AbiPriority(x.Abi)).First();
            keep.Add(chosen.Entry);
            if (list.Count > 1)
            {
                onLog($"Selected split APK for ABI: {chosen.Entry.Name} ({chosen.Abi})");
            }
        }

        foreach (var (_, list) in dpiGroups)
        {
            var chosen = list
                .OrderBy(x => Math.Abs(x.Dpi - deviceDpi))
                .ThenByDescending(x => x.Dpi)
                .First();
            keep.Add(chosen.Entry);
            if (list.Count > 1)
            {
                onLog($"Selected split APK for density: {chosen.Entry.Name} ({chosen.Dpi} dpi)");
            }
        }

        // Preserve original archive ordering and put base/master APK first
        return allApks
            .Where(e => keep.Contains(e))
            .OrderByDescending(e =>
                e.Name.Equals("base.apk", StringComparison.OrdinalIgnoreCase) ||
                e.Name.Contains("master", StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>
    /// Installs an .xapk / .apks / .apkm / split-APK .zip bundle (including optional Android/obb OBB payloads).
    /// Works via cf-win-ctl even when ADB is OFF, with automatic ADB fallback.
    /// </summary>
    public async Task<bool> InstallSplitBundleAsync(
        string bundlePath, int deviceDpi, Action<string> onLog, Action<double>? onProgress = null)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"cfwin_pkg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var extractedApks = new List<string>();
            var extractedObbs = new List<(string LocalPath, string PackageName, string FileName)>();

            onLog($"Reading package archive: {Path.GetFileName(bundlePath)}...");
            await Task.Run(() =>
            {
                using var archive = ZipFile.OpenRead(bundlePath);
                var apkEntries = archive.Entries
                    .Where(e => e.Length > 0 && e.FullName.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                var selectedApks = SelectCompatibleSplitApks(apkEntries, deviceDpi, onLog);
                int idx = 0;
                foreach (var entry in selectedApks)
                {
                    string safeName = Regex.Replace(Path.GetFileName(entry.Name), @"[^A-Za-z0-9._\-]", "_");
                    if (string.IsNullOrWhiteSpace(safeName)) safeName = $"split_{idx}.apk";
                    string dst = Path.Combine(tempDir, $"{idx:D2}_{safeName}");
                    entry.ExtractToFile(dst, overwrite: true);
                    extractedApks.Add(dst);
                    idx++;
                }

                // Extract optional OBB payloads (e.g. XAPK Android/obb/<package>/<file>.obb)
                foreach (var entry in archive.Entries)
                {
                    if (entry.Length <= 0 || !entry.FullName.EndsWith(".obb", StringComparison.OrdinalIgnoreCase))
                        continue;
                    string norm = entry.FullName.Replace('\\', '/');
                    var m = Regex.Match(norm, @"(?:^|/)Android/obb/([^/]+)/([^/]+\.obb)$", RegexOptions.IgnoreCase);
                    if (!m.Success) continue;
                    string pkg = m.Groups[1].Value;
                    string obbName = m.Groups[2].Value;
                    string dst = Path.Combine(tempDir, $"obb_{extractedObbs.Count}_{obbName}");
                    entry.ExtractToFile(dst, overwrite: true);
                    extractedObbs.Add((dst, pkg, obbName));
                }
            });

            if (extractedApks.Count == 0)
            {
                onLog("No APK files found in the archive.");
                return false;
            }

            onLog($"Extracted {extractedApks.Count} APK(s) and {extractedObbs.Count} OBB file(s).");

            return await InstallSplitFilesAsync(extractedApks, extractedObbs, onLog, onProgress);
        }
        catch (Exception ex)
        {
            onLog($"Could not read package archive: {ex.Message}");
            return false;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    public async Task<bool> InstallSplitFilesAsync(
        IReadOnlyList<string> localApkPaths,
        IReadOnlyList<(string LocalPath, string PackageName, string FileName)>? obbs,
        Action<string> onLog,
        Action<double>? onProgress = null)
    {
        if (localApkPaths.Count == 0) return false;
        if (localApkPaths.Count == 1 && (obbs == null || obbs.Count == 0))
        {
            return await InstallApkAsync(localApkPaths[0], onLog, onProgress);
        }

        long totalBytes = localApkPaths.Sum(p => new FileInfo(p).Length) +
                          (obbs?.Sum(o => new FileInfo(o.LocalPath).Length) ?? 0L);
        if (totalBytes <= 0) totalBytes = 1;
        long uploadedSoFar = 0;

        if (IsConnected)
        {
            await _cmdLock.WaitAsync();
            try
            {
                if (_writer != null && _reader != null)
                {
                    string remoteDir = "/data/local/tmp/cf_splits";
                    await _writer.WriteLineAsync($"CLEAN_TMP {remoteDir}");
                    var cleanRep = await _reader.ReadLineAsync();
                    if (cleanRep == null) { CloseClientLocked(); ConnectionChanged?.Invoke(false); return false; }

                    for (int i = 0; i < localApkPaths.Count; i++)
                    {
                        string localApk = localApkPaths[i];
                        long fileLen = new FileInfo(localApk).Length;
                        string safeName = Regex.Replace(Path.GetFileName(localApk), @"[^A-Za-z0-9._\-]", "_");
                        string remoteApk = $"{remoteDir}/{safeName}";
                        long baseBytes = uploadedSoFar;
                        bool upOk = await UploadFileLockedAsync(
                            localApk, remoteApk,
                            p => onProgress?.Invoke(Math.Min(0.99, (baseBytes + p * fileLen) / totalBytes)),
                            onLog);
                        if (!upOk) return false;
                        uploadedSoFar += fileLen;
                    }

                    onLog($"Installing {localApkPaths.Count} split APKs via PackageManager...");
                    await _writer.WriteLineAsync($"INSTALL_SPLIT {remoteDir}");
                    bool splitOk = false;
                    while (true)
                    {
                        var line = await _reader.ReadLineAsync();
                        if (line == null) { CloseClientLocked(); ConnectionChanged?.Invoke(false); return false; }
                        if (line.StartsWith("LOG ", StringComparison.Ordinal))
                        {
                            onLog(line[4..]);
                        }
                        else if (line.StartsWith("OK ", StringComparison.Ordinal))
                        {
                            splitOk = true;
                            break;
                        }
                        else
                        {
                            onLog($"Split APK installation failed: {line}");
                            return false;
                        }
                    }

                    if (!splitOk) return false;

                    if (obbs != null && obbs.Count > 0)
                    {
                        foreach (var obb in obbs)
                        {
                            long fileLen = new FileInfo(obb.LocalPath).Length;
                            string safeObb = Regex.Replace(obb.FileName, @"[^A-Za-z0-9._\-]", "_");
                            string remoteTmp = $"/data/local/tmp/cf_obb/{safeObb}";
                            long baseBytes = uploadedSoFar;
                            onLog($"Installing OBB ({obb.PackageName}/{obb.FileName})...");
                            bool upOk = await UploadFileLockedAsync(
                                obb.LocalPath, remoteTmp,
                                p => onProgress?.Invoke(Math.Min(0.99, (baseBytes + p * fileLen) / totalBytes)),
                                onLog);
                            if (!upOk) return false;
                            uploadedSoFar += fileLen;

                            await _writer.WriteLineAsync($"INSTALL_OBB {remoteTmp} {obb.PackageName} {safeObb}");
                            while (true)
                            {
                                var line = await _reader.ReadLineAsync();
                                if (line == null) { CloseClientLocked(); ConnectionChanged?.Invoke(false); return false; }
                                if (line.StartsWith("LOG ", StringComparison.Ordinal)) onLog(line[4..]);
                                else if (line.StartsWith("OK ", StringComparison.Ordinal)) break;
                                else { onLog($"OBB installation failed: {line}"); return false; }
                            }
                        }
                    }

                    onProgress?.Invoke(1.0);
                    onLog("Package installed.");
                    return true;
                }
            }
            catch (Exception ex)
            {
                onLog($"Package installation via control channel failed: {ex.Message}");
                CloseClientLocked();
                ConnectionChanged?.Invoke(false);
                return false;
            }
            finally { _cmdLock.Release(); }
        }

        // ADB fallback
        onLog($"Installing {localApkPaths.Count} APKs via ADB install-multiple...");
        await RunAdbAsync($"connect {AdbSerial}", _ => { });
        string quotedArgs = string.Join(" ", localApkPaths.Select(p => $"\"{p}\""));
        bool adbOk = await RunAdbAsync($"-s {AdbSerial} install-multiple -r -g {quotedArgs}", onLog);
        if (!adbOk) return false;

        if (obbs != null && obbs.Count > 0)
        {
            foreach (var obb in obbs)
            {
                onLog($"Pushing OBB via ADB: {obb.PackageName}/{obb.FileName}...");
                await RunAdbAsync($"-s {AdbSerial} shell \"mkdir -p '/sdcard/Android/obb/{obb.PackageName}'\"", onLog);
                bool pushOk = await RunAdbAsync($"-s {AdbSerial} push \"{obb.LocalPath}\" \"/sdcard/Android/obb/{obb.PackageName}/{obb.FileName}\"", onLog);
                if (!pushOk) return false;
            }
        }
        onProgress?.Invoke(1.0);
        return true;
    }

    public async Task<bool> FlashZipAsync(string localZipPath, Action<string> onLog, Action<double>? onProgress = null)
    {
        await _cmdLock.WaitAsync();
        try
        {
            if (_writer == null || _reader == null)
            {
                onLog("Cannot apply system ZIP: Android control service (cf-win-ctl) is disconnected.");
                return false;
            }

            string remote = "/data/local/tmp/cf_flash.zip";
            if (!await UploadFileLockedAsync(localZipPath, remote, onProgress, onLog))
                return false;

            onLog("Applying system ZIP (OpenGApps, MindTheGapps, NikGApps, or system overlay)...");
            await _writer.WriteLineAsync($"FLASH_ZIP {remote}");
            while (true)
            {
                var line = await _reader.ReadLineAsync();
                if (line == null)
                {
                    CloseClientLocked();
                    ConnectionChanged?.Invoke(false);
                    onLog("Android control channel disconnected while applying ZIP.");
                    return false;
                }
                if (line.StartsWith("LOG ", StringComparison.Ordinal))
                {
                    onLog(line[4..]);
                }
                else if (line.StartsWith("OK ", StringComparison.Ordinal))
                {
                    onLog("ZIP applied. Restarting Android...");
                    return true;
                }
                else
                {
                    onLog($"Could not apply ZIP: {line}");
                    return false;
                }
            }
        }
        catch (Exception ex)
        {
            onLog($"System ZIP error: {ex.Message}");
            CloseClientLocked();
            ConnectionChanged?.Invoke(false);
            return false;
        }
        finally { _cmdLock.Release(); }
    }

    public async Task<bool> RequestAndroidRebootAsync()
    {
        await _cmdLock.WaitAsync();
        try
        {
            if (_writer == null || _reader == null) return false;
            await _writer.WriteLineAsync("REBOOT");
            var line = await _reader.ReadLineAsync();
            CloseClientLocked();
            ConnectionChanged?.Invoke(false);
            return line != null && line.StartsWith("OK", StringComparison.Ordinal);
        }
        catch
        {
            CloseClientLocked();
            ConnectionChanged?.Invoke(false);
            return false;
        }
        finally { _cmdLock.Release(); }
    }

    private async Task<bool> RunAdbAsync(string args, Action<string> onLog)
    {
        try
        {
            var psi = new ProcessStartInfo(AdbExePath, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            var t1 = Task.Run(async () =>
            {
                while (!proc.StandardOutput.EndOfStream)
                {
                    var l = await proc.StandardOutput.ReadLineAsync();
                    if (!string.IsNullOrWhiteSpace(l)) onLog(l);
                }
            });
            var t2 = Task.Run(async () =>
            {
                while (!proc.StandardError.EndOfStream)
                {
                    var l = await proc.StandardError.ReadLineAsync();
                    if (!string.IsNullOrWhiteSpace(l)) onLog(l);
                }
            });
            await proc.WaitForExitAsync();
            await Task.WhenAll(t1, t2);
            return proc.ExitCode == 0;
        }
        catch (Exception ex)
        {
            onLog($"ADB command failed: {ex.Message}");
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        CloseClientLocked();
        _cmdLock.Dispose();
        _cts.Dispose();
    }
}
