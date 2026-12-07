using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Android14Win.Models;
using Android14Win.Services;
using Microsoft.Win32;

namespace Android14Win;

public partial class MainWindow : Window
{
    private const int WM_ACTIVATE = 0x0006;
    private const int WM_COPYDATA = 0x004A;
    private const int WM_ENTERSIZEMOVE = 0x0231;
    private const int WM_EXITSIZEMOVE = 0x0232;
    private const int WM_CLIPBOARDUPDATE = 0x031D;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_CHAR = 0x0102;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const int WM_IME_STARTCOMPOSITION = 0x010D;
    private const int WM_IME_ENDCOMPOSITION = 0x010E;
    private const int WM_IME_COMPOSITION = 0x010F;
    private const int VK_PROCESSKEY = 0xE5;
    private const int VK_PACKET = 0xE7;
    private const int VK_CONTROL = 0x11;
    private const int VK_V = 0x56;
    private const int GCS_COMPSTR = 0x0008;
    private const int GCS_RESULTSTR = 0x0800;

    // Magic WM_COPYDATA dwData tags sent by cfvmm.exe (CROSVM_1)
    private static readonly IntPtr CF_IME_COMPOSE = new(0x43464901);
    private static readonly IntPtr CF_IME_COMMIT = new(0x43464902);
    private static readonly IntPtr CF_IME_FINISH = new(0x43464903);
    private static readonly IntPtr CF_IME_PASTE = new(0x43464904);

    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT
    {
        public IntPtr dwData;
        public int cbData;
        public IntPtr lpData;
    }

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmGetContext(IntPtr hWnd);

    [DllImport("imm32.dll")]
    private static extern bool ImmReleaseContext(IntPtr hWnd, IntPtr hIMC);

    [DllImport("imm32.dll", CharSet = CharSet.Unicode)]
    private static extern int ImmGetCompositionStringW(IntPtr hIMC, int dwIndex, byte[]? lpBuf, int dwBufLen);

    private readonly string _rootDir;
    private readonly CfVmmHost _vmm;
    private readonly ImeBridgeServer _imeBridge;
    private readonly ControlBridgeServer _ctlBridge;
    private readonly DispatcherTimer _attachTimer;
    private readonly DispatcherTimer _windowOrientDebounceTimer;

    private HwndSource? _hwndSource;
    private VmSettings _settings;
    private bool _taskBusy;
    private bool _vmmStarted;
    private bool _initialFocusApplied;
    private bool _mainImeComposing;
    private ushort? _pendingHighSurrogate;
    private int _rotation; // Actual Android Display 0 rotation: 0=0°, 1=90°, 2=180°, 3=270°
    private int _virtualAccelDeg; // Last virtual accelerometer angle (0/90/180/270) sent to VM
    private bool _inUserResizeMove;
    private long _suppressWindowOrientSyncUntilTick;
    private bool _clipboardListenerRegistered;
    private string? _lastSyncedClipboardText;
    private long _suppressHostClipboardUntilTick;

    public MainWindow()
    {
        InitializeComponent();

        _rootDir = ResolveProjectRoot();
        _settings = VmSettings.Load(_rootDir);

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string adbExe = Path.Combine(localAppData, "Android", "Sdk", "platform-tools", "adb.exe");

        _imeBridge = new ImeBridgeServer();
        _ctlBridge = new ControlBridgeServer(adbExe, $"127.0.0.1:{CfVmmHost.AdbHostPort}");
        _vmm = new CfVmmHost(_rootDir, _settings);

        UpdateResAndGpuBadges();
        AdjustWindowForDimensions(_settings.Width, _settings.Height);

        _vmm.LogMessage += AppendLog;
        _vmm.StatusChanged += SetStatus;
        _vmm.DisplayReady += OnVmmDisplayReady;
        _vmm.GpuInfoDetected += gpuName => Dispatcher.BeginInvoke(() =>
        {
            _detectedGpuName = gpuName;
            UpdateResAndGpuBadges();
        });
        _vmm.LiveFpsUpdated += fps =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                string vs = _settings.VSync ? " VSync" : "";
                string gpuTag = GetActiveGpuShortTag();
                GpuBadge.Text = $"{gpuTag} {fps} FPS{vs}";
            });
        };

        _imeBridge.ConnectionChanged += connected =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                ImeBadge.Text = connected ? "IME+剪貼簿: 同步" : "IME: 等待";
                ImeBadge.Foreground = connected
                    ? new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80))
                    : new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
                if (connected)
                {
                    _ = SyncHostClipboardToAndroidAsync(fromInitialConnect: true);
                }
            });
        };

        _imeBridge.InputFocusChanged += focused =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_imeBridge.IsConnected)
                {
                    ImeBadge.Text = focused ? "IME: 可輸入中文" : "IME+剪貼簿: 同步";
                }
            });
        };

        _imeBridge.ClipboardReceived += text =>
        {
            Dispatcher.BeginInvoke(() => _ = ApplyGuestClipboardToHostAsync(text));
        };

        _imeBridge.GuestRotationChanged += (rot, guestW, guestH) =>
        {
            Dispatcher.BeginInvoke(() => OnGuestRotationChanged(rot, guestW, guestH));
        };

        _windowOrientDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        _windowOrientDebounceTimer.Tick += (_, _) =>
        {
            _windowOrientDebounceTimer.Stop();
            _ = EvaluateWindowOrientationAndSendAccelAsync();
        };
        ViewportHost.SizeChanged += (_, _) =>
        {
            if (!_inUserResizeMove && Environment.TickCount64 >= _suppressWindowOrientSyncUntilTick)
            {
                ScheduleWindowOrientationCheck(immediate: false);
            }
        };
        SystemEvents.DisplaySettingsChanged += OnHostDisplaySettingsChanged;

        _ctlBridge.ConnectionChanged += connected =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                CtlBadge.Text = connected ? "CTL: 就緒" : "CTL: 等待";
                CtlBadge.Foreground = connected
                    ? new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80))
                    : new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
            });
            if (connected)
            {
                _ = OnControlConnectedAsync();
                Dispatcher.BeginInvoke(OnVmmDisplayReady);
            }
        };

        // Periodically ensure cfvmm's CROSVM_1 child window snaps to full client size and disables subWin hit-testing
        _attachTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _attachTimer.Tick += (_, _) =>
        {
            if (DisplayHost.Visibility == Visibility.Visible && DisplayHost.ResizeChildToFit())
            {
                if (LoadingOverlay.Visibility == Visibility.Visible)
                {
                    LoadingOverlay.Visibility = Visibility.Collapsed;
                }
                if (!_initialFocusApplied && IsActive)
                {
                    _initialFocusApplied = true;
                    DisplayHost.FocusGuestWindow();
                }
            }
        };

        DisplayHost.HostHandleCreated += hwnd =>
        {
            Dispatcher.BeginInvoke(() => StartVmmIfNeeded(hwnd));
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwndSource = PresentationSource.FromVisual(this) as HwndSource;
        _hwndSource?.AddHook(WndProcHook);
        if (_hwndSource != null && _hwndSource.Handle != IntPtr.Zero)
        {
            _clipboardListenerRegistered = AddClipboardFormatListener(_hwndSource.Handle);
        }
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE)
        {
            _ = SyncHostClipboardToAndroidAsync(fromInitialConnect: false);
            return IntPtr.Zero;
        }

        if (msg == WM_ENTERSIZEMOVE)
        {
            _inUserResizeMove = true;
            _windowOrientDebounceTimer.Stop();
            return IntPtr.Zero;
        }

        if (msg == WM_EXITSIZEMOVE)
        {
            _inUserResizeMove = false;
            ScheduleWindowOrientationCheck(immediate: true);
            return IntPtr.Zero;
        }

        if (msg == WM_COPYDATA && lParam != IntPtr.Zero)
        {
            var cds = Marshal.PtrToStructure<COPYDATASTRUCT>(lParam);
            if (cds.dwData == CF_IME_COMPOSE || cds.dwData == CF_IME_COMMIT ||
                cds.dwData == CF_IME_FINISH || cds.dwData == CF_IME_PASTE)
            {
                string payload = string.Empty;
                if (cds.cbData > 0 && cds.lpData != IntPtr.Zero)
                {
                    byte[] bytes = new byte[cds.cbData];
                    Marshal.Copy(cds.lpData, bytes, 0, cds.cbData);
                    payload = Encoding.UTF8.GetString(bytes);
                }

                if (cds.dwData == CF_IME_COMPOSE)
                {
                    _imeBridge.SendComposingText(payload);
                }
                else if (cds.dwData == CF_IME_COMMIT)
                {
                    _imeBridge.SendCommitText(payload);
                }
                else if (cds.dwData == CF_IME_FINISH)
                {
                    _imeBridge.SendFinishComposing();
                }
                else if (cds.dwData == CF_IME_PASTE)
                {
                    Dispatcher.BeginInvoke(PasteClipboardToAndroid);
                }

                handled = true;
                return new IntPtr(1);
            }
            return IntPtr.Zero;
        }

        if (msg == WM_ACTIVATE)
        {
            int state = (int)(wParam.ToInt64() & 0xFFFF);
            if (state != 0 && !LogTextBox.IsKeyboardFocusWithin && DisplayHost.Visibility == Visibility.Visible)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () => DisplayHost.FocusGuestWindow());
            }
            return IntPtr.Zero;
        }

        // Seamless fallback if MainWindow itself temporarily holds Win32 keyboard/IME focus
        if (!LogTextBox.IsKeyboardFocusWithin && DisplayHost.Visibility == Visibility.Visible)
        {
            if (msg == WM_IME_STARTCOMPOSITION)
            {
                _mainImeComposing = true;
                return IntPtr.Zero;
            }
            if (msg == WM_IME_COMPOSITION)
            {
                _mainImeComposing = true;
                int flags = (int)lParam.ToInt64();
                IntPtr himc = ImmGetContext(hwnd);
                if (himc != IntPtr.Zero)
                {
                    try
                    {
                        if ((flags & GCS_RESULTSTR) != 0)
                        {
                            string committed = ReadImmString(himc, GCS_RESULTSTR);
                            if (!string.IsNullOrEmpty(committed))
                                _imeBridge.SendCommitText(committed);
                        }
                        if ((flags & GCS_COMPSTR) != 0)
                        {
                            string comp = ReadImmString(himc, GCS_COMPSTR);
                            _imeBridge.SendComposingText(comp);
                        }
                    }
                    finally
                    {
                        ImmReleaseContext(hwnd, himc);
                    }
                }
                if ((flags & GCS_RESULTSTR) != 0)
                {
                    handled = true;
                    return IntPtr.Zero;
                }
                return IntPtr.Zero;
            }
            if (msg == WM_IME_ENDCOMPOSITION)
            {
                _mainImeComposing = false;
                _imeBridge.SendFinishComposing();
                DisplayHost.FocusGuestWindow();
                return IntPtr.Zero;
            }
            if (msg == WM_CHAR)
            {
                ushort cu = (ushort)(wParam.ToInt64() & 0xFFFF);
                if (cu >= 0x80)
                {
                    string? text = null;
                    if (cu >= 0xD800 && cu <= 0xDBFF)
                    {
                        _pendingHighSurrogate = cu;
                    }
                    else if (cu >= 0xDC00 && cu <= 0xDFFF)
                    {
                        if (_pendingHighSurrogate.HasValue)
                        {
                            text = new string(new[] { (char)_pendingHighSurrogate.Value, (char)cu });
                            _pendingHighSurrogate = null;
                        }
                    }
                    else
                    {
                        _pendingHighSurrogate = null;
                        text = char.ConvertFromUtf32(cu);
                    }
                    if (!string.IsNullOrEmpty(text))
                    {
                        _imeBridge.SendCommitText(text);
                    }
                    handled = true;
                    return IntPtr.Zero;
                }
                else if (DisplayHost.HasEmbeddedChild)
                {
                    // Forward synthetic ASCII WM_CHAR (e.g. SendInput KEYEVENTF_UNICODE) to CROSVM_1
                    DisplayHost.ForwardKeyMessage(WM_CHAR, wParam, lParam);
                    handled = true;
                    return IntPtr.Zero;
                }
                return IntPtr.Zero;
            }
            if (msg is WM_KEYDOWN or WM_KEYUP or WM_SYSKEYDOWN or WM_SYSKEYUP)
            {
                int vk = (int)(wParam.ToInt64() & 0xFFFF);
                if (vk == VK_PACKET)
                {
                    // Let TranslateMessage convert VK_PACKET into WM_CHAR, which is forwarded above.
                    DisplayHost.FocusGuestWindow();
                    return IntPtr.Zero;
                }
                if (msg == WM_KEYDOWN && vk == VK_V && (GetKeyState(VK_CONTROL) & 0x8000) != 0)
                {
                    PasteClipboardToAndroid();
                    handled = true;
                    return IntPtr.Zero;
                }
                if (vk != VK_PROCESSKEY && !_mainImeComposing && DisplayHost.HasEmbeddedChild)
                {
                    DisplayHost.FocusGuestWindow();
                    DisplayHost.ForwardKeyMessage(msg, wParam, lParam);
                    handled = true;
                    return IntPtr.Zero;
                }
            }
        }

        return IntPtr.Zero;
    }

    private static string ReadImmString(IntPtr himc, int index)
    {
        int byteLen = ImmGetCompositionStringW(himc, index, null, 0);
        if (byteLen <= 0) return string.Empty;
        byte[] buf = new byte[byteLen];
        int copied = ImmGetCompositionStringW(himc, index, buf, byteLen);
        if (copied <= 0) return string.Empty;
        return Encoding.Unicode.GetString(buf, 0, Math.Min(copied, buf.Length));
    }

    private static string ResolveProjectRoot()
    {
        string? envRoot = Environment.GetEnvironmentVariable("CUTTLEFISH_WIN_ROOT");
        if (!string.IsNullOrWhiteSpace(envRoot) && Directory.Exists(envRoot))
            return envRoot;
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
        {
            if (File.Exists(Path.Combine(dir, "crosvm-bin", "cfvmm.exe")))
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return AppContext.BaseDirectory;
    }

    private string _detectedGpuName = string.Empty;

    private string GetActiveGpuShortTag()
    {
        string name = !string.IsNullOrWhiteSpace(_detectedGpuName) ? _detectedGpuName : _settings.GpuDevice;
        return VulkanGpuEnumerator.GetShortGpuTag(name);
    }

    private bool IsVmNativeLandscape => _settings.Width > _settings.Height;

    private bool IsCurrentGuestLandscape => ((_rotation % 2) == 1) ? !IsVmNativeLandscape : IsVmNativeLandscape;

    private int DesiredAccelDegForWindowOrientation(bool wantLandscape) =>
        (wantLandscape == IsVmNativeLandscape) ? 0 : 90;

    private void UpdateResAndGpuBadges()
    {
        bool rotatedOdd = (_rotation % 2) == 1;
        int w = rotatedOdd ? _settings.Height : _settings.Width;
        int h = rotatedOdd ? _settings.Width : _settings.Height;
        string angleTag = _rotation == 0 ? "" : $" {_rotation * 90}°";
        ResBadge.Text = $"{w}×{h}{angleTag} @{_settings.Dpi}dpi";

        bool isLand = IsCurrentGuestLandscape;
        RotateLabel.Text = isLand ? "轉直向" : "轉橫向";
        BtnRotate.ToolTip = isLand
            ? $"目前：橫向 ({_rotation * 90}°) — 點擊透過虛擬加速度計切換為直向（視窗與 VM 亦會自動雙向同步）"
            : $"目前：直向 ({_rotation * 90}°) — 點擊透過虛擬加速度計切換為橫向（視窗與 VM 亦會自動雙向同步）";

        string fpsLabel = _settings.FpsLimit == 0 ? "無上限" : $"{_settings.FpsLimit} FPS";
        string vs = _settings.VSync ? " VSync" : "";
        string gpuTag = GetActiveGpuShortTag();
        GpuBadge.Text = $"{gpuTag} {fpsLabel}{vs}";
        string fullGpu = !string.IsNullOrWhiteSpace(_detectedGpuName)
            ? _detectedGpuName
            : (string.IsNullOrWhiteSpace(_settings.GpuDevice) ? "自動選擇 GPU" : _settings.GpuDevice);
        GpuBadge.ToolTip = $"{fullGpu} (ANGLE ES 3.2 / Vulkan 1.3)";
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        AppendLog("Windows Host IME + 雙向剪貼簿 + 轉向偵測 Bridge 監聽於 127.0.0.1:27183 (免 ADB)");
        AppendLog("Windows Control + 虛擬加速度計 Bridge 監聽於 127.0.0.1:27184 (免 ADB)");

        DisplayHost.Visibility = Visibility.Visible;
        DisplayHost.UpdateLayout();
        if (DisplayHost.HostHwnd != IntPtr.Zero)
        {
            StartVmmIfNeeded(DisplayHost.HostHwnd);
        }
        _attachTimer.Start();
    }

    private void StartVmmIfNeeded(IntPtr hostHwnd)
    {
        if (_vmmStarted || hostHwnd == IntPtr.Zero) return;
        _vmmStarted = true;
        UpdateDisplayHostVisibility();

        try
        {
            _vmm.Start(hostHwnd);
        }
        catch (Exception ex)
        {
            AppendLog($"啟動失敗：{ex.Message}");
            SetStatus("啟動失敗：" + ex.Message);
            LoadingTitle.Text = "無法啟動 Cuttlefish Android 14";
            LoadingSub.Text = ex.Message;
            LogDrawer.Visibility = Visibility.Visible;
        }
    }

    private void OnVmmDisplayReady()
    {
        Dispatcher.BeginInvoke(() =>
        {
            LoadingOverlay.Visibility = Visibility.Collapsed;
            UpdateDisplayHostVisibility();
            DisplayHost.ResizeChildToFit();
            if (IsActive)
            {
                _initialFocusApplied = true;
                DisplayHost.FocusGuestWindow();
            }
        });
    }

    private async Task OnControlConnectedAsync()
    {
        await RefreshAdbStatusAsync();
        await _ctlBridge.SetDpiAsync(_settings.Dpi);
        await _ctlBridge.SetFpsAsync(_settings.FpsLimit);
        await _ctlBridge.SetVsyncAsync(_settings.VSync);

        // Initialize virtual accelerometer upright matching current host window orientation & enable auto-rotate
        int initDeg = 0;
        await Dispatcher.InvokeAsync(() =>
        {
            double vw = ViewportHost.ActualWidth;
            double vh = ViewportHost.ActualHeight;
            if (vw >= 120 && vh >= 120)
            {
                bool winLand = vw >= vh;
                initDeg = DesiredAccelDegForWindowOrientation(winLand);
            }
            _virtualAccelDeg = initDeg;
        });
        await _ctlBridge.SetAccelerometerRotationAsync(initDeg);
    }

    private void UpdateDisplayHostVisibility()
    {
        bool overlayActive =
            LoadingOverlay.Visibility == Visibility.Visible ||
            DropOverlay.Visibility == Visibility.Visible ||
            TaskOverlay.Visibility == Visibility.Visible;

        DisplayHost.Visibility = overlayActive ? Visibility.Hidden : Visibility.Visible;
        if (!overlayActive)
        {
            DisplayHost.ResizeChildToFit();
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        SystemEvents.DisplaySettingsChanged -= OnHostDisplaySettingsChanged;
        _windowOrientDebounceTimer.Stop();
        if (_clipboardListenerRegistered && _hwndSource != null && _hwndSource.Handle != IntPtr.Zero)
        {
            RemoveClipboardFormatListener(_hwndSource.Handle);
            _clipboardListenerRegistered = false;
        }
        _hwndSource?.RemoveHook(WndProcHook);
        _attachTimer.Stop();
        _vmm.Dispose();
        _imeBridge.Dispose();
        _ctlBridge.Dispose();
    }

    private async Task RefreshAdbStatusAsync()
    {
        var adbOn = await _ctlBridge.GetAdbStatusAsync();
        if (adbOn.HasValue)
        {
            await Dispatcher.InvokeAsync(() => BtnAdbToggle.IsChecked = adbOn.Value);
        }
    }

    private void SetStatus(string text)
    {
        Dispatcher.BeginInvoke(() => StatusText.Text = text);
    }

    private void AppendLog(string line)
    {
        string stamped = $"[{DateTime.Now:HH:mm:ss}] {line}";
        Dispatcher.BeginInvoke(() =>
        {
            LogTextBox.AppendText(stamped + Environment.NewLine);
            if (LogTextBox.Text.Length > 40000)
            {
                LogTextBox.Text = LogTextBox.Text[^20000..];
            }
            LogTextBox.ScrollToEnd();
        });
    }

    private static async Task<string?> TryReadHostClipboardTextAsync()
    {
        for (int i = 0; i < 4; i++)
        {
            try
            {
                if (!Clipboard.ContainsText()) return null;
                return Clipboard.GetText();
            }
            catch (ExternalException)
            {
                await Task.Delay(35);
            }
            catch
            {
                return null;
            }
        }
        return null;
    }

    private static async Task<bool> TryWriteHostClipboardTextAsync(string text)
    {
        for (int i = 0; i < 4; i++)
        {
            try
            {
                Clipboard.SetDataObject(text, true);
                return true;
            }
            catch (ExternalException)
            {
                await Task.Delay(35);
            }
            catch
            {
                return false;
            }
        }
        return false;
    }

    private async Task SyncHostClipboardToAndroidAsync(bool fromInitialConnect)
    {
        if (!_imeBridge.IsConnected) return;
        if (!fromInitialConnect && Environment.TickCount64 < _suppressHostClipboardUntilTick) return;

        string? text = await TryReadHostClipboardTextAsync();
        if (string.IsNullOrEmpty(text)) return;
        if (!fromInitialConnect && string.Equals(text, _lastSyncedClipboardText, StringComparison.Ordinal)) return;

        _lastSyncedClipboardText = text;
        if (_imeBridge.SendSetClipboard(text) && !fromInitialConnect)
        {
            SetStatus($"已同步 Windows 剪貼簿至 Android ({text.Length} 字元)");
        }
    }

    private async Task ApplyGuestClipboardToHostAsync(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (string.Equals(text, _lastSyncedClipboardText, StringComparison.Ordinal)) return;

        _lastSyncedClipboardText = text;
        _suppressHostClipboardUntilTick = Environment.TickCount64 + 1000;
        if (await TryWriteHostClipboardTextAsync(text))
        {
            SetStatus($"已從 Android 複製文字 ({text.Length} 字元) 至 Windows 剪貼簿");
        }
    }

    private void PasteClipboardToAndroid()
    {
        try
        {
            if (!Clipboard.ContainsText()) return;
            string clip = Clipboard.GetText();
            if (string.IsNullOrEmpty(clip)) return;
            _lastSyncedClipboardText = clip;
            _imeBridge.SendSetClipboard(clip);
            if (_imeBridge.SendCommitText(clip))
            {
                SetStatus($"已貼上文字 ({clip.Length} 字元) 至 Android");
            }
            else
            {
                SetStatus("HostImeBridge 尚未連線，請確認 Android 已開機完成");
            }
        }
        catch { }
    }

    // ---- Settings Dialog (Resolution / DPI / FPS Limit / VSync / CPU / RAM) ----
    private async void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_taskBusy) return;

        var dlg = new SettingsWindow(_settings) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        var next = dlg.ResultSettings;
        bool needRestart = next.RequiresRestartComparedTo(_settings);
        bool dpiChanged = next.Dpi != _settings.Dpi;

        _settings = next;
        _settings.Save(_rootDir);
        _vmm.UpdateSettings(_settings);
        _rotation = 0;
        _virtualAccelDeg = 0;
        DisplayHost.SetGuestRotation(0);
        UpdateResAndGpuBadges();

        if (!needRestart)
        {
            if (dpiChanged)
            {
                bool ok = await _ctlBridge.SetDpiAsync(_settings.Dpi);
                AppendLog($"已即時套用 DPI = {_settings.Dpi} (ok={ok})");
                SetStatus(ok ? $"DPI 已即時更新為 {_settings.Dpi}" : "DPI 已儲存，將於開機連線後套用");
            }
            DisplayHost.FocusGuestWindow();
            return;
        }

        // Apply new Resolution / FPS Limit / VSync / GPU / CPU / RAM via fast ~7s VM restart
        _initialFocusApplied = false;
        _detectedGpuName = string.Empty;
        AdjustWindowForDimensions(_settings.Width, _settings.Height);
        string fpsDesc = _settings.FpsLimit == 0 ? "無上限" : $"{_settings.FpsLimit} FPS";
        string vsDesc = _settings.VSync ? "VSync ON" : "VSync OFF";
        string gpuDesc = string.IsNullOrWhiteSpace(_settings.GpuDevice) ? "自動 GPU" : _settings.GpuDevice;
        LoadingTitle.Text = "正在套用新設定並重新啟動 Android 14...";
        LoadingSub.Text = $"{gpuDesc} · {_settings.Width}×{_settings.Height} / {_settings.Dpi} DPI / {fpsDesc} / {vsDesc}";
        LoadingOverlay.Visibility = Visibility.Visible;
        UpdateDisplayHostVisibility();
        await _vmm.RestartAsync(_ctlBridge);
    }

    // ---- Right-Side Toolbar & Bidirectional Virtual Accelerometer Rotation ----
    private void OnHostDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() => ScheduleWindowOrientationCheck(immediate: false));
    }

    private void ScheduleWindowOrientationCheck(bool immediate)
    {
        if (Environment.TickCount64 < _suppressWindowOrientSyncUntilTick) return;
        _windowOrientDebounceTimer.Stop();
        if (immediate)
        {
            _ = EvaluateWindowOrientationAndSendAccelAsync();
        }
        else
        {
            _windowOrientDebounceTimer.Start();
        }
    }

    private async Task EvaluateWindowOrientationAndSendAccelAsync()
    {
        if (!_ctlBridge.IsConnected) return;
        if (_inUserResizeMove) return;
        if (Environment.TickCount64 < _suppressWindowOrientSyncUntilTick) return;
        if (WindowState == WindowState.Minimized) return;

        double vw = ViewportHost.ActualWidth;
        double vh = ViewportHost.ActualHeight;
        if (vw < 120 || vh < 120) return;

        // Hysteresis prevents flickering when window is near-square
        bool wantLandscape;
        if (vw >= vh * 1.15) wantLandscape = true;
        else if (vh >= vw * 1.15) wantLandscape = false;
        else return;

        int desiredDeg = DesiredAccelDegForWindowOrientation(wantLandscape);
        if (desiredDeg == _virtualAccelDeg && wantLandscape == IsCurrentGuestLandscape)
            return;

        _virtualAccelDeg = desiredDeg;
        string orientLabel = wantLandscape ? "橫向" : "直向";
        AppendLog($"偵測視窗轉為{orientLabel} ({(int)vw}×{(int)vh}) → 傳送虛擬加速度計 ({desiredDeg}°) 至 VM");
        SetStatus($"偵測視窗轉為{orientLabel} → 已發送虛擬加速度計 ({desiredDeg}°)");
        await _ctlBridge.SetAccelerometerRotationAsync(desiredDeg);
    }

    private async void BtnRotate_Click(object sender, RoutedEventArgs e)
    {
        // Single button toggles between natural orientation (0°) and perpendicular orientation (90°)
        int targetRot = ((_rotation % 2) == 0) ? 1 : 0;
        int targetDeg = targetRot * 90;
        bool targetLandscape = ((targetRot % 2) == 1) ? !IsVmNativeLandscape : IsVmNativeLandscape;
        string orientLabel = targetLandscape ? "橫向" : "直向";

        _virtualAccelDeg = targetDeg;
        int rotBefore = _rotation;
        SetStatus($"正在透過虛擬加速度計旋轉為{orientLabel} ({targetDeg}°)...");

        bool ok = await _ctlBridge.SetAccelerometerRotationAsync(targetDeg);
        if (!ok)
        {
            SetStatus("虛擬加速度計尚未連線，請等待 Android 開機完成");
        }
        else
        {
            AppendLog($"使用者按下旋轉按鈕 → 傳送虛擬加速度計 ({targetDeg}° / {orientLabel}) 至 VM");
            _ = Task.Run(async () =>
            {
                await Task.Delay(1600);
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (_virtualAccelDeg == targetDeg && _rotation == rotBefore && (_rotation % 2) != targetRot)
                    {
                        SetStatus($"虛擬加速度計已設為 {targetDeg}°（目前前景 App 鎖定方向）");
                    }
                });
            });
        }
        DisplayHost.FocusGuestWindow();
    }

    private void OnGuestRotationChanged(int guestRotation, int guestW, int guestH)
    {
        guestRotation = ((guestRotation % 4) + 4) % 4;
        bool changed = guestRotation != _rotation;
        _rotation = guestRotation;
        _virtualAccelDeg = guestRotation * 90;

        bool rotatedOdd = (_rotation % 2) == 1;
        int w = guestW > 0 ? guestW : (rotatedOdd ? _settings.Height : _settings.Width);
        int h = guestH > 0 ? guestH : (rotatedOdd ? _settings.Width : _settings.Height);
        bool guestIsLandscape = w > h;

        UpdateResAndGpuBadges();

        // Update GPU rotation BEFORE resizing the window to eliminate any transient sideways frame.
        DisplayHost.SetGuestRotation(_rotation);

        // Only auto-resize the host window when its current orientation does NOT already match the VM
        // (preserves user's custom dragged window size when a manual window resize triggered the VM rotation).
        double vw = ViewportHost.ActualWidth;
        double vh = ViewportHost.ActualHeight;
        bool windowAlreadyMatches = vw >= 120 && vh >= 120 && (guestIsLandscape ? (vw >= vh) : (vh >= vw));
        if (!windowAlreadyMatches)
        {
            _suppressWindowOrientSyncUntilTick = Environment.TickCount64 + 1200;
            AdjustWindowForDimensions(w, h);
        }

        DisplayHost.ResizeChildToFit();

        // Re-sync child HWND & GPU projection once WPF completes layout pass for the new window dimensions.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            DisplayHost.ResizeChildToFit();
            DisplayHost.SetGuestRotation(_rotation);
        });

        if (changed)
        {
            string orient = guestIsLandscape ? "橫向" : "直向";
            AppendLog($"偵測到 VM 已轉向：{orient} ({_rotation * 90}°, {w}×{h}) → 自動同步視窗與 GPU 畫面");
            SetStatus($"VM 已自動切換為{orient} ({_rotation * 90}°)");
        }
    }

    private void AdjustWindowForDimensions(int w, int h)
    {
        if (WindowState == WindowState.Maximized) return;
        _suppressWindowOrientSyncUntilTick = Environment.TickCount64 + 1200;
        double workH = SystemParameters.WorkArea.Height - 40;
        double workW = SystemParameters.WorkArea.Width - 40;
        const double sideBarW = 86;
        const double chromeH = 68;

        double newW, newH;
        if (w > h) // Landscape
        {
            double targetW = Math.Min(1120, workW - sideBarW);
            double targetH = targetW * h / w;
            if (targetH + chromeH > workH)
            {
                targetH = workH - chromeH;
                targetW = targetH * w / h;
            }
            newW = Math.Max(MinWidth, targetW + sideBarW);
            newH = Math.Max(MinHeight, targetH + chromeH);
        }
        else // Portrait
        {
            double targetH = Math.Min(820, workH - chromeH);
            double targetW = targetH * w / h;
            if (targetW + sideBarW > workW)
            {
                targetW = workW - sideBarW;
                targetH = targetW * h / w;
            }
            newW = Math.Max(MinWidth, targetW + sideBarW);
            newH = Math.Max(MinHeight, targetH + chromeH);
        }

        if (_hwndSource != null && _hwndSource.Handle != IntPtr.Zero)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            int pxW = Math.Max(1, (int)Math.Round(newW * dpi.DpiScaleX));
            int pxH = Math.Max(1, (int)Math.Round(newH * dpi.DpiScaleY));
            SetWindowPos(_hwndSource.Handle, IntPtr.Zero, 0, 0, pxW, pxH, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
        }
        else
        {
            Width = newW;
            Height = newH;
        }
    }

    private async void BtnBack_Click(object sender, RoutedEventArgs e)
    {
        await _ctlBridge.SendKeyAsync(ControlBridgeServer.KeyBack);
        DisplayHost.FocusGuestWindow();
    }

    private async void BtnHome_Click(object sender, RoutedEventArgs e)
    {
        await _ctlBridge.SendKeyAsync(ControlBridgeServer.KeyHome);
        DisplayHost.FocusGuestWindow();
    }

    private async void BtnRecents_Click(object sender, RoutedEventArgs e)
    {
        await _ctlBridge.SendKeyAsync(ControlBridgeServer.KeyAppSwitch);
        DisplayHost.FocusGuestWindow();
    }

    private async void BtnVolUp_Click(object sender, RoutedEventArgs e)
    {
        await _ctlBridge.SendKeyAsync(ControlBridgeServer.KeyVolumeUp);
        DisplayHost.FocusGuestWindow();
    }

    private async void BtnVolDown_Click(object sender, RoutedEventArgs e)
    {
        await _ctlBridge.SendKeyAsync(ControlBridgeServer.KeyVolumeDown);
        DisplayHost.FocusGuestWindow();
    }

    private void BtnToggleLog_Click(object sender, RoutedEventArgs e)
    {
        LogDrawer.Visibility = LogDrawer.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            DisplayHost.ResizeChildToFit();
            DisplayHost.FocusGuestWindow();
        });
    }

    private async void BtnAdbToggle_Click(object sender, RoutedEventArgs e)
    {
        bool wantOn = BtnAdbToggle.IsChecked == true;
        BtnAdbToggle.IsEnabled = false;
        try
        {
            var (ok, actualOn, msg) = await _ctlBridge.SetAdbEnabledAsync(wantOn);
            BtnAdbToggle.IsChecked = actualOn;
            AppendLog(msg);
            SetStatus(msg);
            if (!ok)
            {
                MessageBox.Show(this, msg, "ADB 開關", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            BtnAdbToggle.IsEnabled = true;
            DisplayHost.FocusGuestWindow();
        }
    }

    private static bool IsSupportedPackageFile(string path) =>
        path.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".xapk", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".apks", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".apkm", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    private async void BtnInstallPackage_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "選擇要安裝的 Android 套件 (.apk / .xapk / .apks / .apkm / .zip)",
            Filter = "Android 套件 (*.apk;*.xapk;*.apks;*.apkm;*.zip)|*.apk;*.xapk;*.apks;*.apkm;*.zip|" +
                     "應用程式 (*.apk;*.xapk;*.apks;*.apkm)|*.apk;*.xapk;*.apks;*.apkm|" +
                     "系統 ZIP 套件 (*.zip)|*.zip|所有檔案 (*.*)|*.*",
            Multiselect = true,
        };
        if (dlg.ShowDialog(this) == true && dlg.FileNames.Length > 0)
        {
            await HandleInstallFilesAsync(dlg.FileNames);
        }
    }

    private async Task HandleInstallFilesAsync(string[] files)
    {
        // If user selected/dropped multiple .apk files together and they look like split APKs, install in one session.
        var apkFiles = files.Where(f => f.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)).ToList();
        if (apkFiles.Count > 1 && apkFiles.Count == files.Length &&
            apkFiles.Any(f =>
            {
                string n = Path.GetFileName(f).ToLowerInvariant();
                return n.Contains("split") || n.Contains("config.") || n.Contains("arm64") || n.Contains("x86_64") || n == "base.apk";
            }))
        {
            await RunInstallSplitApkFilesAsync(apkFiles);
            return;
        }

        foreach (var file in files)
        {
            if (file.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
            {
                await RunInstallApkAsync(file);
            }
            else if (file.EndsWith(".xapk", StringComparison.OrdinalIgnoreCase) ||
                     file.EndsWith(".apks", StringComparison.OrdinalIgnoreCase) ||
                     file.EndsWith(".apkm", StringComparison.OrdinalIgnoreCase))
            {
                await RunInstallBundleAsync(file);
            }
            else if (file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                var kind = ControlBridgeServer.ClassifyZipArchive(file);
                if (kind == ControlBridgeServer.ZipPackageKind.ApkBundle)
                {
                    await RunInstallBundleAsync(file);
                }
                else
                {
                    await RunFlashZipAsync(file);
                    break; // System ZIP flash triggers automatic reboot
                }
            }
        }
    }

    private async void BtnReboot_Click(object sender, RoutedEventArgs e)
    {
        if (_taskBusy) return;
        _initialFocusApplied = false;
        _rotation = 0;
        _virtualAccelDeg = 0;
        DisplayHost.SetGuestRotation(0);
        UpdateResAndGpuBadges();
        AdjustWindowForDimensions(_settings.Width, _settings.Height);
        LoadingTitle.Text = "正在重新啟動 Cuttlefish Android 14...";
        LoadingOverlay.Visibility = Visibility.Visible;
        UpdateDisplayHostVisibility();
        await _vmm.RestartAsync(_ctlBridge);
    }

    // ---- Drag & Drop (.apk / .xapk / .apks / .apkm / .zip) ----
    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files != null && files.Any(IsSupportedPackageFile))
            {
                e.Effects = DragDropEffects.Copy;
                DropOverlay.Visibility = Visibility.Visible;
                UpdateDisplayHostVisibility();
                e.Handled = true;
                return;
            }
        }
        e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        UpdateDisplayHostVisibility();
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        UpdateDisplayHostVisibility();
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var files = e.Data.GetData(DataFormats.FileDrop) as string[];
        if (files == null || files.Length == 0) return;

        await HandleInstallFilesAsync(files);
    }

    private async Task RunInstallBundleAsync(string bundlePath)
    {
        if (_taskBusy) return;
        _taskBusy = true;
        LogDrawer.Visibility = Visibility.Visible;
        TaskOverlay.Visibility = Visibility.Visible;
        UpdateDisplayHostVisibility();
        string ext = Path.GetExtension(bundlePath).TrimStart('.').ToUpperInvariant();
        TaskTitle.Text = $"正在安裝 {ext}：{Path.GetFileName(bundlePath)}";
        TaskDetail.Text = "解壓並上傳 Split APK...";
        TaskProgress.IsIndeterminate = false;
        TaskProgress.Value = 0;

        try
        {
            bool ok = await _ctlBridge.InstallSplitBundleAsync(
                bundlePath,
                _settings.Dpi,
                log =>
                {
                    AppendLog(log);
                    Dispatcher.BeginInvoke(() => TaskDetail.Text = log);
                },
                prog => Dispatcher.BeginInvoke(() =>
                {
                    TaskProgress.Value = prog * 100.0;
                    if (prog >= 0.99) TaskProgress.IsIndeterminate = true;
                }));

            SetStatus(ok ? $"{ext} 安裝完成：{Path.GetFileName(bundlePath)}" : $"{ext} 安裝失敗（請查看日誌）");
            if (!ok)
            {
                MessageBox.Show(this, $"{ext} 安裝失敗，請查看下方日誌輸出。", $"安裝 {ext}", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            TaskOverlay.Visibility = Visibility.Collapsed;
            UpdateDisplayHostVisibility();
            _taskBusy = false;
            DisplayHost.FocusGuestWindow();
        }
    }

    private async Task RunInstallSplitApkFilesAsync(IReadOnlyList<string> apkPaths)
    {
        if (_taskBusy) return;
        _taskBusy = true;
        LogDrawer.Visibility = Visibility.Visible;
        TaskOverlay.Visibility = Visibility.Visible;
        UpdateDisplayHostVisibility();
        TaskTitle.Text = $"正在安裝 Split APK（共 {apkPaths.Count} 個）";
        TaskDetail.Text = "上傳並安裝中...";
        TaskProgress.IsIndeterminate = false;
        TaskProgress.Value = 0;

        try
        {
            bool ok = await _ctlBridge.InstallSplitFilesAsync(
                apkPaths,
                obbs: null,
                log =>
                {
                    AppendLog(log);
                    Dispatcher.BeginInvoke(() => TaskDetail.Text = log);
                },
                prog => Dispatcher.BeginInvoke(() =>
                {
                    TaskProgress.Value = prog * 100.0;
                    if (prog >= 0.99) TaskProgress.IsIndeterminate = true;
                }));

            SetStatus(ok ? $"Split APK 安裝完成（{apkPaths.Count} 個）" : "Split APK 安裝失敗（請查看日誌）");
            if (!ok)
            {
                MessageBox.Show(this, "Split APK 安裝失敗，請查看下方日誌輸出。", "安裝套件", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            TaskOverlay.Visibility = Visibility.Collapsed;
            UpdateDisplayHostVisibility();
            _taskBusy = false;
            DisplayHost.FocusGuestWindow();
        }
    }

    private async Task RunInstallApkAsync(string apkPath)
    {
        if (_taskBusy) return;
        _taskBusy = true;
        LogDrawer.Visibility = Visibility.Visible;
        TaskOverlay.Visibility = Visibility.Visible;
        UpdateDisplayHostVisibility();
        TaskTitle.Text = $"正在安裝 APK：{Path.GetFileName(apkPath)}";
        TaskDetail.Text = "上傳並安裝中...";
        TaskProgress.IsIndeterminate = false;
        TaskProgress.Value = 0;

        try
        {
            bool ok = await _ctlBridge.InstallApkAsync(
                apkPath,
                log =>
                {
                    AppendLog(log);
                    Dispatcher.BeginInvoke(() => TaskDetail.Text = log);
                },
                prog => Dispatcher.BeginInvoke(() =>
                {
                    TaskProgress.Value = prog * 100.0;
                    if (prog >= 1.0) TaskProgress.IsIndeterminate = true;
                }));

            SetStatus(ok ? $"APK 安裝完成：{Path.GetFileName(apkPath)}" : "APK 安裝失敗（請查看日誌）");
            if (!ok)
            {
                MessageBox.Show(this, "APK 安裝失敗，請查看下方日誌輸出。", "安裝 APK", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            TaskOverlay.Visibility = Visibility.Collapsed;
            UpdateDisplayHostVisibility();
            _taskBusy = false;
        }
    }

    private async Task RunFlashZipAsync(string zipPath)
    {
        if (_taskBusy) return;
        var confirm = MessageBox.Show(
            this,
            $"即將刷入系統 ZIP 套件：\n{Path.GetFileName(zipPath)}\n\n套用完成後 Android 14 VM 將會自動重新啟動。確定要繼續嗎？",
            "刷入 ZIP 套件",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        _taskBusy = true;
        LogDrawer.Visibility = Visibility.Visible;
        TaskOverlay.Visibility = Visibility.Visible;
        UpdateDisplayHostVisibility();
        TaskTitle.Text = $"正在刷入 ZIP：{Path.GetFileName(zipPath)}";
        TaskDetail.Text = "準備上傳 ZIP...";
        TaskProgress.IsIndeterminate = false;
        TaskProgress.Value = 0;

        try
        {
            bool ok = await _ctlBridge.FlashZipAsync(
                zipPath,
                log =>
                {
                    AppendLog(log);
                    Dispatcher.BeginInvoke(() => TaskDetail.Text = log);
                },
                prog => Dispatcher.BeginInvoke(() =>
                {
                    TaskProgress.Value = prog * 100.0;
                    if (prog >= 1.0) TaskProgress.IsIndeterminate = true;
                }));

            if (ok)
            {
                TaskTitle.Text = "ZIP 安裝完成，正在自動重新啟動 Android...";
                TaskProgress.IsIndeterminate = true;
                await _vmm.RestartAsync(_ctlBridge);
                await Task.Delay(1500);
                LoadingTitle.Text = "ZIP 已套用，正在重新啟動 Android 14...";
                LoadingOverlay.Visibility = Visibility.Visible;
            }
            else
            {
                MessageBox.Show(this, "ZIP 刷入失敗，請查看下方日誌輸出。", "安裝 ZIP", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            TaskOverlay.Visibility = Visibility.Collapsed;
            UpdateDisplayHostVisibility();
            _taskBusy = false;
        }
    }
}
