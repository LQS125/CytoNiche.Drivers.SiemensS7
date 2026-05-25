using S7.Net;

namespace CytoNiche.Drivers.SiemensS7
{
    /// <summary>
    /// Siemens S7 驱动配置（强类型）。
    /// 通常由 DriverFactory 从 DeviceDefinition.Settings 反序列化获得。
    /// </summary>
    public sealed record SiemensS7DriverSettings(
        CpuType CpuType,
        string IpAddress,
        short Rack = 0,
        short Slot = 1,
        int ReadTimeoutMs = 3000,
        int WriteTimeoutMs = 3000,
        int MaxReadBlockBytes = 200, // 单次块读最大字节数（保守值）
        int ReadMergeGapBytes = 4, // 合并间隙阈值（用少量过读换更少IO）
        string? HealthCheckAddress = null
    );
}
