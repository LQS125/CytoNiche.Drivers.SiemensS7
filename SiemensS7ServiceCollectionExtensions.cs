using CytoNiche.Platform.Abstractions.Drivers;
using CytoNiche.Platform.Runtime.Driver;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CytoNiche.Drivers.SiemensS7
{
    // 依赖注入（DI）扩展方法
    public static class SiemensS7ServiceCollectionExtensions
    {
        
        public static IServiceCollection AddSiemensS7Driver(this IServiceCollection services)
        {
            if (services is null) throw new ArgumentNullException(nameof(services));
            // 以单例生命周期注册 DriverFactoryRegistry，并将其作为 IDriverFactoryRegistry 接口的实现。
            services.TryAddSingleton<IDriverFactoryRegistry, DriverFactoryRegistry>();
            // 将 SiemensS7DriverFactory 以 IDriverFactory 接口的形式注册，且支持多个实现的集合注入（IEnumerable<IDriverFactory>）
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IDriverFactory, SiemensS7DriverFactory>());

            return services;
        }
    }
}
