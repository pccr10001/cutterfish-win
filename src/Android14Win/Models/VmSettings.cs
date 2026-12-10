using System.IO;
using System.Text.Json;

namespace Android14Win.Models;

public sealed class VmSettings
{
    public int Width { get; set; } = 720;
    public int Height { get; set; } = 1080;
    public int Dpi { get; set; } = 320;
    /// <summary>0 = Unlimited (無上限), 60 = 60 FPS, 120 = 120 FPS</summary>
    public int FpsLimit { get; set; } = 0;
    /// <summary>True = DWM VSync ON, False = VSync OFF</summary>
    public bool VSync { get; set; } = false;
    public int CpuCores { get; set; } = 8;
    public int MemoryMb { get; set; } = 9216;
    /// <summary>Empty = Auto (prefer discrete GPU), otherwise exact Vulkan physical device name for ANDROID_EMU_VK_SELECT_GPU</summary>
    public string GpuDevice { get; set; } = "";
    public bool CpuAstcDecode { get; set; }
    public string Language { get; set; } = "zh-TW";

    public int EffectiveRefreshRate => FpsLimit switch
    {
        60 => 60,
        120 => 120,
        _ => 240, // Unlimited mode exposes high EDID refresh rate
    };

    public void Normalize()
    {
        Width = Math.Clamp(Width, 360, 3840);
        Height = Math.Clamp(Height, 360, 3840);
        // gfxstream requires display width to be a multiple of 8 (b/156110663)
        Width -= Width % 8;
        Height -= Height % 2;
        Dpi = Math.Clamp(Dpi, 120, 640);
        if (FpsLimit != 0 && FpsLimit != 60 && FpsLimit != 120)
            FpsLimit = 0;
        CpuCores = Math.Clamp(CpuCores, 2, 16);
        MemoryMb = Math.Clamp(MemoryMb, 2048, 16384);
        GpuDevice = (GpuDevice ?? string.Empty).Trim();
        Language = Language == "en" ? "en" : "zh-TW";
    }

    public VmSettings Clone() => new()
    {
        Width = Width,
        Height = Height,
        Dpi = Dpi,
        FpsLimit = FpsLimit,
        VSync = VSync,
        CpuCores = CpuCores,
        MemoryMb = MemoryMb,
        GpuDevice = GpuDevice,
        CpuAstcDecode = CpuAstcDecode,
        Language = Language,
    };

    public bool RequiresRestartComparedTo(VmSettings other) =>
        Width != other.Width ||
        Height != other.Height ||
        FpsLimit != other.FpsLimit ||
        VSync != other.VSync ||
        CpuCores != other.CpuCores ||
        MemoryMb != other.MemoryMb ||
        CpuAstcDecode != other.CpuAstcDecode ||
        !string.Equals(GpuDevice, other.GpuDevice, StringComparison.OrdinalIgnoreCase);

    public static string GetConfigPath(string rootDir) => Path.Combine(rootDir, "vm-settings.json");

    public static VmSettings Load(string rootDir)
    {
        string path = GetConfigPath(rootDir);
        try
        {
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<VmSettings>(File.ReadAllText(path));
                if (loaded != null)
                {
                    loaded.Normalize();
                    return loaded;
                }
            }
        }
        catch { }
        return new VmSettings();
    }

    public void Save(string rootDir)
    {
        Normalize();
        string path = GetConfigPath(rootDir);
        var opts = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(path, JsonSerializer.Serialize(this, opts));
    }
}
