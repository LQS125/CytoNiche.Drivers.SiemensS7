using CytoNiche.Platform.Abstractions.Drivers;
using CytoNiche.Platform.Abstractions.Drivers.Models;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CytoNiche.Drivers.SiemensS7
{
    /// <summary>
    /// SiemensS7 驱动工厂：从 DeviceDefinition 创建 SiemensS7Driver。
    /// </summary>
    /// 
    // sealed：该类不能被继承 
    // 主构造函数：(ILoggerFactory loggerFactory) 
    // 实现接口 IDriverFactory：表明这是一个驱动工厂，必须实现 DriverType 属性和 CreateDriver 方法。
    public sealed class SiemensS7DriverFactory(ILoggerFactory loggerFactory) : IDriverFactory // sealed：该类不能被继承
    {
        // 静态字段 – JSON 序列化选项
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter() } // 支持枚举字符串，如 "S71200"
        };
        // 实例字段与构造函数
        private readonly ILoggerFactory _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        // 接口属性 DriverType
        public string DriverType => SiemensS7Driver.DriverTypeConst;
        // 核心方法 CreateDriver
        public IDriver CreateDriver(DeviceDefinition device)
        {
            // 参数校验
            if (device is null) throw new ArgumentNullException(nameof(device));
            // 驱动类型匹配
            if (!string.Equals(device.DriverType, DriverType, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"驱动类型不匹配。Factory='{DriverType}'，Device='{device.DriverType}'，Name='{device.Name}'，Revision={device.Revision}。");
            }
            // 解析并验证配置
            var settings = ParseAndValidateSettings(device);
            // 创建驱动实例 日志记录器
            var logger = _loggerFactory.CreateLogger<SiemensS7Driver>();
            // 返回驱动实例
            return new SiemensS7Driver(device.DeviceId, settings, logger);
        }
        // 私有方法 ParseAndValidateSettings
        private static SiemensS7DriverSettings ParseAndValidateSettings(DeviceDefinition device)
        {
            SiemensS7DriverSettings settings;

            try
            {
                // 反序列化配置
                settings = device.Settings.Deserialize<SiemensS7DriverSettings>(JsonOptions)
                           ?? throw new InvalidOperationException("配置反序列化结果为 null。");
            }
            // 处理异常 捕获序列化异常
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
            {
                throw new InvalidOperationException(
                    $"解析 SiemensS7 驱动配置失败。Name='{device.Name}'，Revision={device.Revision}，SettingsKind={device.Settings.ValueKind}。",
                    ex);
            }
            // 业务校验: IpAddress不能为空，ReadTimeoutMs、WriteTimeoutMs、Rack、Slot 必须大于 0
            if (string.IsNullOrWhiteSpace(settings.IpAddress))
            {
                throw new InvalidOperationException(
                    $"SiemensS7 配置无效：IpAddress 为空。Name='{device.Name}'，Revision={device.Revision}。");
            }

            if (settings.ReadTimeoutMs <= 0 || settings.WriteTimeoutMs <= 0)
            {
                throw new InvalidOperationException(
                    $"SiemensS7 配置无效：ReadTimeoutMs/WriteTimeoutMs 必须大于 0。ReadTimeoutMs={settings.ReadTimeoutMs}，WriteTimeoutMs={settings.WriteTimeoutMs}，Name='{device.Name}'，Revision={device.Revision}。");
            }

            if (settings.Rack < 0 || settings.Slot < 0)
            {
                throw new InvalidOperationException(
                    $"SiemensS7 配置无效：Rack/Slot 必须大于等于 0。Rack={settings.Rack}，Slot={settings.Slot}，Name='{device.Name}'，Revision={device.Revision}。");
            }
            // 返回设置对象
            return settings;
        }
    }
}
