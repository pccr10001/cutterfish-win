using System.Windows;
using System.Windows.Controls;
using Android14Win.Models;
using Android14Win.Services;

namespace Android14Win;

public partial class SettingsWindow : Window
{
    private bool _updatingUi = true;
    private readonly IReadOnlyList<VulkanGpuInfo> _gpus;
    public VmSettings ResultSettings { get; private set; }

    public SettingsWindow(VmSettings current)
    {
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height;
        _gpus = VulkanGpuEnumerator.EnumerateGpus();
        ResultSettings = current.Clone();
        PopulateGpuCombo(ResultSettings.GpuDevice);
        LoadIntoUi(ResultSettings);
    }

    private void PopulateGpuCombo(string? savedGpu)
    {
        CmbGpu.Items.Clear();
        CmbGpu.Items.Add(new ComboBoxItem
        {
            Content = Ui.Text("自動選擇（優先獨立顯卡）", "Auto (prefer discrete GPU)"),
            Tag = string.Empty,
        });

        bool matchedSaved = string.IsNullOrWhiteSpace(savedGpu);
        foreach (var gpu in _gpus)
        {
            CmbGpu.Items.Add(new ComboBoxItem
            {
                Content = Ui.Language == "en" ? $"{gpu.Name} (Vulkan {gpu.ApiVersionText})" : gpu.DisplayLabel,
                Tag = gpu.Name,
            });
            if (!matchedSaved && string.Equals(gpu.Name, savedGpu, StringComparison.OrdinalIgnoreCase))
            {
                matchedSaved = true;
            }
        }

        if (!matchedSaved && !string.IsNullOrWhiteSpace(savedGpu))
        {
            CmbGpu.Items.Add(new ComboBoxItem
            {
                Content = Ui.Text($"{savedGpu}（已儲存，目前未偵測）", $"{savedGpu} (saved, not detected)"),
                Tag = savedGpu,
            });
        }
    }

    private void LoadIntoUi(VmSettings s)
    {
        _updatingUi = true;
        try
        {
            TxtWidth.Text = s.Width.ToString();
            TxtHeight.Text = s.Height.ToString();
            SelectResPresetMatching(s.Width, s.Height);

            SldDpi.Value = s.Dpi;
            TxtDpi.Text = s.Dpi.ToString();

            RbFps60.IsChecked = s.FpsLimit == 60;
            RbFps120.IsChecked = s.FpsLimit == 120;
            RbFpsUnlimited.IsChecked = s.FpsLimit != 60 && s.FpsLimit != 120;

            ChkVsync.IsChecked = s.VSync;
            ChkCpuAstc.IsChecked = s.CpuAstcDecode;
            SelectComboByTag(CmbLanguage, s.Language, fallbackIndex: 0);

            SelectComboByTag(CmbGpu, s.GpuDevice, fallbackIndex: 0);
            SelectComboByTag(CmbCpu, s.CpuCores.ToString(), fallbackIndex: 2);
            SelectComboByTag(CmbRam, s.MemoryMb.ToString(), fallbackIndex: 3);
        }
        finally
        {
            _updatingUi = false;
        }
    }

    private void SelectResPresetMatching(int w, int h)
    {
        string key = $"{w}x{h}";
        foreach (ComboBoxItem item in CmbResPreset.Items)
        {
            if (item.Tag as string == key)
            {
                CmbResPreset.SelectedItem = item;
                return;
            }
        }
        CmbResPreset.SelectedIndex = CmbResPreset.Items.Count - 1; // custom
    }

    private static void SelectComboByTag(ComboBox cb, string tag, int fallbackIndex)
    {
        foreach (ComboBoxItem item in cb.Items)
        {
            if (string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                cb.SelectedItem = item;
                return;
            }
        }
        if (cb.Items.Count > 0)
        {
            cb.SelectedIndex = Math.Clamp(fallbackIndex, 0, cb.Items.Count - 1);
        }
    }

    private void CmbResPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi) return;
        if (CmbResPreset.SelectedItem is ComboBoxItem item && item.Tag is string tag && tag.Contains('x'))
        {
            var parts = tag.Split('x');
            if (parts.Length == 2)
            {
                _updatingUi = true;
                TxtWidth.Text = parts[0];
                TxtHeight.Text = parts[1];
                _updatingUi = false;
            }
        }
    }

    private void CustomRes_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_updatingUi) return;
        if (int.TryParse(TxtWidth.Text, out int w) && int.TryParse(TxtHeight.Text, out int h))
        {
            _updatingUi = true;
            SelectResPresetMatching(w, h);
            _updatingUi = false;
        }
    }

    private void BtnSwapRes_Click(object sender, RoutedEventArgs e)
    {
        _updatingUi = true;
        try
        {
            (TxtWidth.Text, TxtHeight.Text) = (TxtHeight.Text, TxtWidth.Text);
            if (int.TryParse(TxtWidth.Text, out int w) && int.TryParse(TxtHeight.Text, out int h))
            {
                SelectResPresetMatching(w, h);
            }
        }
        finally
        {
            _updatingUi = false;
        }
    }

    private void SldDpi_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingUi || TxtDpi == null) return;
        _updatingUi = true;
        TxtDpi.Text = ((int)Math.Round(SldDpi.Value)).ToString();
        _updatingUi = false;
    }

    private void TxtDpi_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_updatingUi || SldDpi == null) return;
        if (int.TryParse(TxtDpi.Text, out int d))
        {
            _updatingUi = true;
            SldDpi.Value = Math.Clamp(d, 120, 640);
            _updatingUi = false;
        }
    }

    private void BtnDpiChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && int.TryParse(btn.Tag as string, out int dpi))
        {
            _updatingUi = true;
            SldDpi.Value = dpi;
            TxtDpi.Text = dpi.ToString();
            _updatingUi = false;
        }
    }

    private void BtnReset_Click(object sender, RoutedEventArgs e)
    {
        LoadIntoUi(new VmSettings { Language = (CmbLanguage.SelectedItem as ComboBoxItem)?.Tag as string ?? Ui.Language });
    }

    private void BtnApply_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(TxtWidth.Text.Trim(), out int w) || w < 360 || w > 3840)
        {
            MessageBox.Show(this, Ui.Text("寬度必須介於 360 到 3840 之間。", "Width must be between 360 and 3840."), Ui.Text("設定驗證", "Settings validation"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!int.TryParse(TxtHeight.Text.Trim(), out int h) || h < 360 || h > 3840)
        {
            MessageBox.Show(this, Ui.Text("高度必須介於 360 到 3840 之間。", "Height must be between 360 and 3840."), Ui.Text("設定驗證", "Settings validation"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!int.TryParse(TxtDpi.Text.Trim(), out int dpi) || dpi < 120 || dpi > 640)
        {
            MessageBox.Show(this, Ui.Text("DPI 必須介於 120 到 640 之間。", "DPI must be between 120 and 640."), Ui.Text("設定驗證", "Settings validation"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        int fpsLimit = RbFps60.IsChecked == true ? 60 : (RbFps120.IsChecked == true ? 120 : 0);
        int cpu = int.TryParse((CmbCpu.SelectedItem as ComboBoxItem)?.Tag as string, out int c) ? c : 8;
        int ram = int.TryParse((CmbRam.SelectedItem as ComboBoxItem)?.Tag as string, out int r) ? r : 9216;
        string gpuDevice = ((CmbGpu.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty).Trim();

        var next = new VmSettings
        {
            Width = w,
            Height = h,
            Dpi = dpi,
            FpsLimit = fpsLimit,
            VSync = ChkVsync.IsChecked == true,
            CpuCores = cpu,
            MemoryMb = ram,
            GpuDevice = gpuDevice,
            CpuAstcDecode = ChkCpuAstc.IsChecked == true,
            Language = (CmbLanguage.SelectedItem as ComboBoxItem)?.Tag as string ?? Ui.Language,
        };
        next.Normalize();
        ResultSettings = next;
        DialogResult = true;
    }
}
