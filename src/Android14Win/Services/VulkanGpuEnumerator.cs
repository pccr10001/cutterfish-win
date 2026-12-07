using System.Runtime.InteropServices;
using System.Text;

namespace Android14Win.Services;

public sealed record VulkanGpuInfo(
    string Name,
    uint VendorId,
    uint DeviceId,
    uint DeviceType,
    uint ApiVersion)
{
    public string DeviceTypeLabel => DeviceType switch
    {
        2 => "獨顯", // VK_PHYSICAL_DEVICE_TYPE_DISCRETE_GPU
        1 => "內顯", // VK_PHYSICAL_DEVICE_TYPE_INTEGRATED_GPU
        3 => "虛擬 GPU", // VK_PHYSICAL_DEVICE_TYPE_VIRTUAL_GPU
        4 => "軟體渲染", // VK_PHYSICAL_DEVICE_TYPE_CPU
        _ => "GPU",
    };

    public string ApiVersionText => $"{(ApiVersion >> 22) & 0x7Fu}.{(ApiVersion >> 12) & 0x3FFu}";

    public string DisplayLabel => $"{Name}（{DeviceTypeLabel} · Vulkan {ApiVersionText}）";
}

/// <summary>
/// Enumerates host Vulkan physical devices directly via vulkan-1.dll so the GPU names
/// match gfxstream's ANDROID_EMU_VK_SELECT_GPU (VkPhysicalDeviceProperties.deviceName) exactly.
/// </summary>
public static class VulkanGpuEnumerator
{
    private const uint VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO = 1;
    private const int VK_SUCCESS = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct VkInstanceCreateInfo
    {
        public uint sType;
        public IntPtr pNext;
        public uint flags;
        public IntPtr pApplicationInfo;
        public uint enabledLayerCount;
        public IntPtr ppEnabledLayerNames;
        public uint enabledExtensionCount;
        public IntPtr ppEnabledExtensionNames;
    }

    [DllImport("vulkan-1.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int vkCreateInstance(
        ref VkInstanceCreateInfo pCreateInfo,
        IntPtr pAllocator,
        out IntPtr pInstance);

    [DllImport("vulkan-1.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern void vkDestroyInstance(IntPtr instance, IntPtr pAllocator);

    [DllImport("vulkan-1.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int vkEnumeratePhysicalDevices(
        IntPtr instance,
        ref uint pPhysicalDeviceCount,
        [Out] IntPtr[]? pPhysicalDevices);

    [DllImport("vulkan-1.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern void vkGetPhysicalDeviceProperties(
        IntPtr physicalDevice,
        IntPtr pProperties);

    public static IReadOnlyList<VulkanGpuInfo> EnumerateGpus()
    {
        var results = new List<VulkanGpuInfo>();
        IntPtr instance = IntPtr.Zero;
        IntPtr propsBuf = IntPtr.Zero;
        try
        {
            var createInfo = new VkInstanceCreateInfo
            {
                sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO,
            };
            if (vkCreateInstance(ref createInfo, IntPtr.Zero, out instance) != VK_SUCCESS ||
                instance == IntPtr.Zero)
            {
                return results;
            }

            uint count = 0;
            if (vkEnumeratePhysicalDevices(instance, ref count, null) != VK_SUCCESS || count == 0)
            {
                return results;
            }

            var devices = new IntPtr[count];
            if (vkEnumeratePhysicalDevices(instance, ref count, devices) != VK_SUCCESS)
            {
                return results;
            }

            // VkPhysicalDeviceProperties is 824 bytes on x64; allocate 1024 bytes for safety.
            // Standard C layout:
            //   0x00: uint32 apiVersion
            //   0x04: uint32 driverVersion
            //   0x08: uint32 vendorID
            //   0x0C: uint32 deviceID
            //   0x10: uint32 deviceType
            //   0x14: char   deviceName[256]
            propsBuf = Marshal.AllocHGlobal(1024);
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < count; i++)
            {
                if (devices[i] == IntPtr.Zero) continue;
                vkGetPhysicalDeviceProperties(devices[i], propsBuf);

                uint apiVersion = unchecked((uint)Marshal.ReadInt32(propsBuf, 0x00));
                uint vendorId = unchecked((uint)Marshal.ReadInt32(propsBuf, 0x08));
                uint deviceId = unchecked((uint)Marshal.ReadInt32(propsBuf, 0x0C));
                uint deviceType = unchecked((uint)Marshal.ReadInt32(propsBuf, 0x10));

                byte[] nameBytes = new byte[256];
                Marshal.Copy(IntPtr.Add(propsBuf, 0x14), nameBytes, 0, 256);
                int nul = Array.IndexOf(nameBytes, (byte)0);
                string name = Encoding.UTF8.GetString(nameBytes, 0, nul >= 0 ? nul : 256).Trim();
                if (string.IsNullOrEmpty(name) || !seenNames.Add(name)) continue;

                results.Add(new VulkanGpuInfo(name, vendorId, deviceId, deviceType, apiVersion));
            }

            // Sort: Discrete (2) -> Integrated (1) -> Virtual (3) -> Other (0) -> CPU (4)
            results.Sort((a, b) => Priority(a.DeviceType).CompareTo(Priority(b.DeviceType)));
        }
        catch
        {
            // vulkan-1.dll unavailable or ICD error; caller falls back to Auto-only list.
        }
        finally
        {
            if (propsBuf != IntPtr.Zero) Marshal.FreeHGlobal(propsBuf);
            if (instance != IntPtr.Zero)
            {
                try { vkDestroyInstance(instance, IntPtr.Zero); } catch { }
            }
        }
        return results;
    }

    private static int Priority(uint deviceType) => deviceType switch
    {
        2 => 0, // Discrete
        1 => 1, // Integrated
        3 => 2, // Virtual
        0 => 3, // Other
        4 => 4, // CPU
        _ => 5,
    };

    public static string GetShortGpuTag(string? gpuName)
    {
        if (string.IsNullOrWhiteSpace(gpuName)) return "GPU";
        if (gpuName.Contains("RTX", StringComparison.OrdinalIgnoreCase)) return "RTX";
        if (gpuName.Contains("GTX", StringComparison.OrdinalIgnoreCase)) return "GTX";
        if (gpuName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) return "NVIDIA";
        if (gpuName.Contains("Radeon", StringComparison.OrdinalIgnoreCase) ||
            gpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase)) return "AMD";
        if (gpuName.Contains("Intel", StringComparison.OrdinalIgnoreCase)) return "Intel";
        return "GPU";
    }
}
