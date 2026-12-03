using System.Runtime.InteropServices;

namespace DeskBox.Platform;

/// <summary>
/// NVIDIA 显卡实时遥测（NVML）：GPU 温度 + GPU 占用率。
/// </summary>
/// <remarks>
/// <para>
/// 为什么需要它：D3DKMT 的引擎占用率在「混合显卡 + 远程虚拟显示器」的机器上会一直读成 0
/// （本机 Dell G15 5530 实测：DXGI 枚举出的第一个适配器是 <c>Todesk Virtual Display Adapter</c>）。
/// NVML 是直接问 NVIDIA 驱动要「这块独显」的温度与利用率，数值与 NVIDIA App 浮层的读数一致。
/// </para>
/// <para>
/// <c>nvml.dll</c> 随 NVIDIA 驱动安装在 <c>%WINDIR%\System32</c>。没装 NVIDIA 卡或没装驱动的机器上，
/// <see cref="TryRead"/> 返回 <c>false</c>（不抛异常），调用方按原有 DXGI/D3DKMT 路径回退。
/// </para>
/// <para>
/// 只会枚举 NVIDIA 自己的物理 GPU，所以固定用索引 0（多卡机器上也够用：状态条显示的是"主力 N 卡"）。
/// </para>
/// </remarks>
internal static class NvmlGpuTelemetry
{
    private const string NvmlLibrary = "nvml.dll";
    private const int NvmlSuccess = 0;

    /// <summary>NVML_TEMPERATURE_GPU：读核心温度而不是显存/热点温度。</summary>
    private const uint NvmlTemperatureGpu = 0;

    private static readonly object Gate = new();
    private static bool _probed;
    private static bool _available;
    private static IntPtr _device;

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint Gpu;
        public uint Memory;
    }

    /// <summary>
    /// 读取 GPU 核心温度（摄氏）与 GPU 利用率（0~100）。
    /// </summary>
    /// <param name="temperatureC">成功后为核心温度；失败为 0。</param>
    /// <param name="utilizationPercent">成功后为 0~100 的利用率；该值为 -1 表示驱动没给利用率。</param>
    /// <returns>至少读到一项时为 <c>true</c>；NVML 不可用时为 <c>false</c>。</returns>
    public static bool TryRead(out int temperatureC, out double utilizationPercent)
    {
        temperatureC = 0;
        utilizationPercent = -1;

        if (!EnsureInitialized())
        {
            return false;
        }

        bool any = false;

        if (nvmlDeviceGetTemperature(_device, NvmlTemperatureGpu, out uint temperature) == NvmlSuccess)
        {
            temperatureC = (int)temperature;
            any = true;
        }

        if (nvmlDeviceGetUtilizationRates(_device, out NvmlUtilization utilization) == NvmlSuccess)
        {
            utilizationPercent = utilization.Gpu;
            any = true;
        }

        return any;
    }

    /// <summary>
    /// 懒初始化：只在第一次采样时探测 nvml.dll / 设备句柄，之后的采样零分配。
    /// </summary>
    /// <remarks>
    /// 显式吞掉 <see cref="DllNotFoundException"/> / <see cref="EntryPointNotFoundException"/> /
    /// <see cref="BadImageFormatException"/>：这三种都等价于"这台机器没有可用的 NVML"，
    /// 不该让一次采样把整个指标 tick 打断。
    /// </remarks>
    private static bool EnsureInitialized()
    {
        if (_probed)
        {
            return _available;
        }

        lock (Gate)
        {
            if (_probed)
            {
                return _available;
            }

            _probed = true;
            try
            {
                if (nvmlInit_v2() != NvmlSuccess)
                {
                    return false;
                }

                if (nvmlDeviceGetCount_v2(out uint count) != NvmlSuccess || count == 0)
                {
                    _ = nvmlShutdown();
                    return false;
                }

                if (nvmlDeviceGetHandleByIndex_v2(0, out IntPtr handle) != NvmlSuccess || handle == IntPtr.Zero)
                {
                    _ = nvmlShutdown();
                    return false;
                }

                _device = handle;
                _available = true;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                _available = false;
            }

            return _available;
        }
    }

    [DllImport(NvmlLibrary, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int nvmlInit_v2();

    [DllImport(NvmlLibrary, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int nvmlShutdown();

    [DllImport(NvmlLibrary, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int nvmlDeviceGetCount_v2(out uint deviceCount);

    [DllImport(NvmlLibrary, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);

    [DllImport(NvmlLibrary, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int nvmlDeviceGetTemperature(IntPtr device, uint sensorType, out uint temperature);

    [DllImport(NvmlLibrary, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);
}