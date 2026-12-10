using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using Android14Win.Models;

namespace Android14Win.Services;

/// <summary>
/// Manages native Windows Cuttlefish VMM (cfvmm.exe) using Google AEHD v2.2 (gvm)
/// and direct RTX 4070 Ti SUPER gfxstream GPU rendering embedded into a Win32 child HWND.
/// Supports configurable Resolution, DPI, FPS Limit (Unlimited/60/120), and VSync.
/// ZERO QEMU, ZERO WHP/Hyper-V, ZERO frame streaming.
/// </summary>
public sealed class CfVmmHost : IDisposable
{
    public const int AdbHostPort = 15555;

    private readonly string _binDir;
    private readonly string _runDir;
    private readonly string _vmmExe;
    private Process? _brokerProc;
    private StreamWriter? _vmmLogWriter;
    private readonly object _vmmLogLock = new();
    private IntPtr _parentHwnd;
    private VmSettings _settings;
    private bool _disposed;
    private bool _displaySignaled;

    public bool IsRunning => _brokerProc is { HasExited: false };
    public VmSettings Settings => _settings;
    public string ActiveGpuName { get; private set; } = string.Empty;

    public event Action<string>? LogMessage;
    public event Action<string>? StatusChanged;
    public event Action? DisplayReady;
    public event Action<string>? GpuInfoDetected;
    public event Action<int>? LiveFpsUpdated;

    public CfVmmHost(string rootDir, VmSettings initialSettings)
    {
        _binDir = Path.Combine(rootDir, "crosvm-bin");
        _runDir = Path.Combine(rootDir, "cf-img", "run");
        _vmmExe = Path.Combine(_binDir, "cfvmm.exe");
        _settings = initialSettings.Clone();
        _settings.Normalize();
    }

    public void UpdateSettings(VmSettings newSettings)
    {
        _settings = newSettings.Clone();
        _settings.Normalize();
    }

    public void Start(IntPtr parentHwnd)
    {
        if (_disposed) return;
        _parentHwnd = parentHwnd;
        _displaySignaled = false;
        ActiveGpuName = string.Empty;

        if (!File.Exists(_vmmExe))
            throw new FileNotFoundException($"VMM executable not found: {_vmmExe}");

        string kernelPath = Path.Combine(_runDir, "kernel");
        string initrdPath = Path.Combine(_runDir, "initrd.img");
        string diskPath = Path.Combine(_runDir, "os_disk.img");
        string kernelLogPath = Path.Combine(_runDir, "kernel.log");

        if (!File.Exists(kernelPath) || !File.Exists(initrdPath) || !File.Exists(diskPath))
            throw new FileNotFoundException($"Cuttlefish Android 14 boot image not found ({_runDir})");

        KillStaleCfVmm();

        int w = _settings.Width;
        int h = _settings.Height;
        int dpi = _settings.Dpi;
        int rr = _settings.EffectiveRefreshRate;

        string gpuArg =
            $"backend=gfxstream,egl=false,gles=false,glx=false,surfaceless=false,vulkan=true,wsi=vk," +
            $"renderer-features=Minigbm:enabled,max-num-displays=1," +
            $"displays=[[mode=windowed[{w},{h}],refresh-rate={rr},dpi=[{dpi},{dpi}]]]";

        string kernelParams =
            "console=hvc0 earlycon=uart8250,io,0x3f8,115200 root=/dev/ram0 " +
            "androidboot.hardware=cutf_cvm androidboot.selinux=permissive " +
            "nopv no_timer_check clocksource=tsc tsc=reliable " +
            "androidboot.hardware.egl=angle androidboot.hardware.vulkan=ranchu " +
            "androidboot.opengles.version=196610";

        var psi = new ProcessStartInfo
        {
            FileName = _vmmExe,
            WorkingDirectory = _binDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        psi.ArgumentList.Add("run-mp");
        psi.ArgumentList.Add("--cpus");
        psi.ArgumentList.Add(_settings.CpuCores.ToString());
        psi.ArgumentList.Add("--mem");
        psi.ArgumentList.Add(_settings.MemoryMb.ToString());
        psi.ArgumentList.Add("--kernel-log-file");
        psi.ArgumentList.Add(kernelLogPath);
        psi.ArgumentList.Add("--initrd");
        psi.ArgumentList.Add(initrdPath);
        psi.ArgumentList.Add("--params");
        psi.ArgumentList.Add(kernelParams);
        psi.ArgumentList.Add("--rwdisk");
        psi.ArgumentList.Add(diskPath);
        psi.ArgumentList.Add("--gpu");
        psi.ArgumentList.Add(gpuArg);
        psi.ArgumentList.Add("--multi-touch");
        psi.ArgumentList.Add($"path=touch0,width={w},height={h}");
        psi.ArgumentList.Add("--display-window-keyboard");
        psi.ArgumentList.Add(kernelPath);

        string curPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        psi.Environment["PATH"] = $"{_binDir};{curPath}";
        psi.Environment["CROSVM_HOSTFWD"] = $"{AdbHostPort}:5555";
        psi.Environment["CROSVM_FPS_LIMIT"] = _settings.FpsLimit.ToString();
        psi.Environment["CROSVM_VSYNC"] = _settings.VSync ? "1" : "0";
        psi.Environment.Remove("ANDROID_EMU_VK_LOG_CALLS");
        psi.Environment.Remove("CROSVM_GUEST_AVX");
        psi.Environment["GFXSTREAM_ASTC_CPU_DECODE"] = _settings.CpuAstcDecode ? "1" : "0";
        if (!string.IsNullOrWhiteSpace(_settings.GpuDevice))
        {
            psi.Environment["ANDROID_EMU_VK_SELECT_GPU"] = _settings.GpuDevice;
        }
        else
        {
            psi.Environment.Remove("ANDROID_EMU_VK_SELECT_GPU");
        }
        if (parentHwnd != IntPtr.Zero)
        {
            psi.Environment["CROSVM_PARENT_HWND"] = $"0x{parentHwnd.ToInt64():x}";
        }

        string fpsDesc = _settings.FpsLimit == 0 ? "Unlimited" : $"{_settings.FpsLimit} FPS";
        string vsyncDesc = _settings.VSync ? "VSync ON" : "VSync OFF";
        string gpuDesc = string.IsNullOrWhiteSpace(_settings.GpuDevice) ? "Auto GPU" : _settings.GpuDevice;
        string astc = _settings.CpuAstcDecode ? "CPU (experimental)" : "GPU";
        LogMessage?.Invoke($"Starting cfvmm.exe (AEHD, {gpuDesc}, {_settings.CpuCores} vCPU, {_settings.MemoryMb} MB, {w}x{h}, {dpi} DPI, {fpsDesc}, {vsyncDesc}, ASTC: {astc})");
        StatusChanged?.Invoke(Ui.Text("正在啟動 Cuttlefish Android 14…", "Starting Cuttlefish Android 14…"));

        _brokerProc = Process.Start(psi) ?? throw new InvalidOperationException("Could not start cfvmm.exe");
        ulong l3Mask = TryGetSingleL3CcdMask(_settings.CpuCores, out int l3Count);
        if (l3Mask != 0)
        {
            IntPtr affinityPtr = (IntPtr)unchecked((long)l3Mask);
            try { _brokerProc.ProcessorAffinity = affinityPtr; } catch { }
            LogMessage?.Invoke($"Detected {l3Count} L3 groups. Pinned VMM to one L3 group (0x{l3Mask:X}).");
            // Re-apply after child cfvmm.exe processes spawn so every vCPU & gfxstream child inherits the same L3 CCD.
            _ = Task.Run(async () =>
            {
                foreach (int delayMs in new[] { 500, 2000 })
                {
                    await Task.Delay(delayMs).ConfigureAwait(false);
                    if (_disposed) return;
                    foreach (var p in Process.GetProcessesByName("cfvmm"))
                    {
                        try
                        {
                            if (p.ProcessorAffinity != affinityPtr)
                                p.ProcessorAffinity = affinityPtr;
                        }
                        catch { }
                        finally { p.Dispose(); }
                    }
                }
            });
        }
        string vmmLogPath = Path.Combine(_runDir, "vmm_last.log");
        lock (_vmmLogLock)
        {
            try { _vmmLogWriter?.Dispose(); } catch { }
            _vmmLogWriter = null;
            try
            {
                var fs = new FileStream(vmmLogPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                _vmmLogWriter = new StreamWriter(fs) { AutoFlush = false };
            }
            catch
            {
                try
                {
                    string fallbackLog = Path.Combine(_runDir, $"vmm_last_{Environment.ProcessId}.log");
                    var fs = new FileStream(fallbackLog, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    _vmmLogWriter = new StreamWriter(fs) { AutoFlush = false };
                    LogMessage?.Invoke($"vmm_last.log is in use; writing to {Path.GetFileName(fallbackLog)}.");
                }
                catch { }
            }
            if (_vmmLogWriter != null)
            {
                _vmmLogWriter.WriteLine($"=== cfvmm.exe started {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} ===");
                _vmmLogWriter.WriteLine($"Args: --cpus {_settings.CpuCores} --mem {_settings.MemoryMb} --gpu {gpuArg}");
                _vmmLogWriter.Flush();
            }
        }
        _brokerProc.EnableRaisingEvents = true;
        _brokerProc.Exited += (_, _) =>
        {
            int code = -1;
            try { code = _brokerProc?.ExitCode ?? -1; } catch { }
            WriteVmmLog($"[EXIT] cfvmm.exe exited (ExitCode={code})", flushNow: true);
            if (!_disposed)
            {
                LogMessage?.Invoke($"cfvmm.exe exited (ExitCode={code})");
                StatusChanged?.Invoke(Ui.Text("Android 14 VM 已停止", "Android 14 VM stopped"));
            }
        };

        _ = Task.Run(() => PumpStreamAsync(_brokerProc.StandardOutput, isErr: false));
        _ = Task.Run(() => PumpStreamAsync(_brokerProc.StandardError, isErr: true));
    }

    private long _suppressedUnderruns;
    private long _lastUnderrunSummaryTick;
    private int _vmmLogPendingLines;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformationEx(
        int relationshipType,
        IntPtr buffer,
        ref uint returnedLength);

    /// <summary>
    /// On multi-CCD CPUs (e.g., AMD Ryzen 9 9950X/7950X/5950X with 2+ L3 cache domains),
    /// returns the Group-0 logical processor affinity mask for the first L3 cache domain
    /// when it has enough logical CPUs to host all VM vCPUs + host RenderThread without
    /// crossing Infinity Fabric. Returns 0 on single-L3 CPUs (no-op).
    /// </summary>
    private static ulong TryGetSingleL3CcdMask(int vcpuCount, out int l3DomainCount)
    {
        l3DomainCount = 0;
        const int RelationCache = 2;
        uint len = 0;
        GetLogicalProcessorInformationEx(RelationCache, IntPtr.Zero, ref len);
        if (len == 0) return 0;

        IntPtr buf = Marshal.AllocHGlobal((int)len);
        try
        {
            if (!GetLogicalProcessorInformationEx(RelationCache, buf, ref len)) return 0;
            var l3Masks = new List<ulong>();
            int offset = 0;
            while (offset + 8 <= (int)len)
            {
                int rel = Marshal.ReadInt32(buf, offset);
                int size = Marshal.ReadInt32(buf, offset + 4);
                if (size <= 0 || offset + size > (int)len) break;
                // SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX (x64):
                //   +0x00 Relationship (4), +0x04 Size (4)
                //   CACHE_RELATIONSHIP starts at +0x08:
                //     +0x08 Level (BYTE), +0x09 Associativity (BYTE), +0x0A LineSize (WORD),
                //     +0x0C CacheSize (DWORD), +0x10 Type (DWORD), +0x14 Reserved[18],
                //     +0x26 GroupCount (WORD), +0x28 GroupMask.Mask (ULONG_PTR, 8 bytes), +0x30 Group (WORD)
                if (rel == RelationCache && size >= 0x32)
                {
                    byte level = Marshal.ReadByte(buf, offset + 0x08);
                    ushort group = (ushort)Marshal.ReadInt16(buf, offset + 0x30);
                    if (level == 3 && group == 0)
                    {
                        ulong mask = unchecked((ulong)Marshal.ReadInt64(buf, offset + 0x28));
                        if (mask != 0 && !l3Masks.Contains(mask))
                        {
                            l3Masks.Add(mask);
                        }
                    }
                }
                offset += size;
            }
            l3DomainCount = l3Masks.Count;
            if (l3Masks.Count < 2) return 0;
            // Pick the first L3 CCD with enough logical processors (at least vcpuCount + 2 headroom for gfxstream)
            foreach (ulong m in l3Masks)
            {
                if (BitOperations.PopCount(m) >= vcpuCount + 2)
                {
                    return m;
                }
            }
            return 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private void WriteVmmLog(string line, bool flushNow = false)
    {
        line = Ui.LogText(line);
        lock (_vmmLogLock)
        {
            try
            {
                _vmmLogWriter?.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {line}");
                if (flushNow || ++_vmmLogPendingLines >= 32)
                {
                    _vmmLogWriter?.Flush();
                    _vmmLogPendingLines = 0;
                }
            }
            catch { }
        }
    }

    private async Task PumpStreamAsync(StreamReader reader, bool isErr)
    {
        try
        {
            while (true)
            {
                string? line = await reader.ReadLineAsync();
                if (line == null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                // Suppress high-frequency virtio-snd underrun spam (~200 lines/s) from hammering
                // disk I/O and the WPF UI dispatcher thread.
                if (line.Contains("Underrun. No new DescriptorChain", StringComparison.Ordinal))
                {
                    long n = Interlocked.Increment(ref _suppressedUnderruns);
                    long now = Environment.TickCount64;
                    long prev = Volatile.Read(ref _lastUnderrunSummaryTick);
                    if (now - prev >= 30_000 &&
                        Interlocked.CompareExchange(ref _lastUnderrunSummaryTick, now, prev) == prev)
                    {
                        WriteVmmLog($"[ERR] [virtio-snd] suppressed {n} audio underrun log lines");
                    }
                    continue;
                }

                bool isImportant = line.Contains("ERROR", StringComparison.Ordinal) ||
                                   line.Contains("FATAL", StringComparison.Ordinal) ||
                                   line.Contains("panic", StringComparison.OrdinalIgnoreCase) ||
                                   line.Contains("VkDevice:", StringComparison.Ordinal) ||
                                   line.Contains("Selecting Vulkan device:", StringComparison.Ordinal);
                WriteVmmLog(isErr ? "[ERR] " + line : "[OUT] " + line, flushNow: isImportant);

                // Parse live presented FPS emitted once per second by VirtioGpu frame pacer
                int fpsIdx = line.IndexOf("CROSVM_LIVE_FPS=", StringComparison.Ordinal);
                if (fpsIdx >= 0)
                {
                    string num = line[(fpsIdx + "CROSVM_LIVE_FPS=".Length)..].Trim();
                    if (int.TryParse(num, out int fps))
                    {
                        LiveFpsUpdated?.Invoke(fps);
                    }
                    continue;
                }

                if (line.Contains("Selecting Vulkan device:", StringComparison.Ordinal))
                {
                    LogMessage?.Invoke("[GPU] " + line);
                    string gpuName = "Vulkan GPU";
                    int idx = line.IndexOf("Selecting Vulkan device:", StringComparison.Ordinal);
                    if (idx >= 0)
                    {
                        string tail = line[(idx + "Selecting Vulkan device:".Length)..].Trim();
                        int comma = tail.IndexOf(',');
                        gpuName = comma > 0 ? tail[..comma].Trim() : tail;
                    }
                    ActiveGpuName = gpuName;
                    GpuInfoDetected?.Invoke(gpuName);
                }
                else if (line.Contains("Graphics Adapter", StringComparison.Ordinal) ||
                         line.Contains("Graphics API Version", StringComparison.Ordinal) ||
                         line.Contains("glInteropSupported", StringComparison.Ordinal) ||
                         line.Contains("Frame pacer initialized", StringComparison.Ordinal) ||
                         line.Contains("Using GVM version", StringComparison.Ordinal) ||
                         line.Contains("slirp add_hostfwd", StringComparison.Ordinal) ||
                         line.Contains("Creating surface", StringComparison.Ordinal) ||
                         line.Contains("Positioning embedded child window", StringComparison.Ordinal) ||
                         line.Contains("Updating host viewport size", StringComparison.Ordinal) ||
                         line.Contains("ERROR", StringComparison.Ordinal) ||
                         line.Contains("FATAL", StringComparison.Ordinal) ||
                         line.Contains("panic", StringComparison.OrdinalIgnoreCase))
                {
                    LogMessage?.Invoke(isErr ? "[VMM] " + line : "[GPU] " + line);
                }

                if (!_displaySignaled &&
                    (line.Contains("Finished updating host viewport size", StringComparison.Ordinal) ||
                     line.Contains("Positioning embedded child window", StringComparison.Ordinal)))
                {
                    _displaySignaled = true;
                    string fpsDesc = _settings.FpsLimit == 0 ? Ui.Text("無上限", "Unlimited") : $"{_settings.FpsLimit} FPS";
                    string vsyncDesc = _settings.VSync ? "VSync ON" : "VSync OFF";
                    StatusChanged?.Invoke($"{Ui.Text("Android 14 執行中", "Android 14 running")} ({_settings.Width}×{_settings.Height} / {_settings.Dpi} DPI / {fpsDesc} / {vsyncDesc})");
                    DisplayReady?.Invoke();
                }
            }
        }
        catch { }
    }

    public async Task RestartAsync(ControlBridgeServer? ctl)
    {
        StatusChanged?.Invoke(Ui.Text("正在重新啟動 Android…", "Restarting Android…"));
        LogMessage?.Invoke("Syncing disks and restarting cfvmm.exe...");

        if (ctl is { IsConnected: true })
        {
            try { await ctl.RequestAndroidRebootAsync(); } catch { }
            await Task.Delay(1200);
        }

        Stop();
        await Task.Delay(600);
        Start(_parentHwnd);
    }

    public void Stop()
    {
        try
        {
            if (_brokerProc != null && !_brokerProc.HasExited)
            {
                _brokerProc.Kill(entireProcessTree: true);
                _brokerProc.WaitForExit(3000);
            }
        }
        catch { }
        try { _brokerProc?.Dispose(); } catch { }
        _brokerProc = null;
        lock (_vmmLogLock)
        {
            try { _vmmLogWriter?.Dispose(); } catch { }
            _vmmLogWriter = null;
        }
        KillStaleCfVmm();
    }

    private static void KillStaleCfVmm()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("cfvmm"))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                try { p.Dispose(); } catch { }
            }
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
