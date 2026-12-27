using Microsoft.Extensions.Configuration;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JARVIS.Scheduling;

public static class SchedulingModule
{
    public static IServiceCollection AddScheduling(this IServiceCollection services)
    {
        services.AddSingleton<ScheduleStore>(sp => new ScheduleStore(
            sp.GetRequiredService<JarvisDatabase>(),
            sp.GetRequiredService<IEventBus>(),
            sp.GetRequiredService<ILogger<ScheduleStore>>(),
            sp.GetService<IConfiguration>()?["JARVIS:DataDirectory"]));

        services.AddSingleton<IScheduleManagement>(sp => sp.GetRequiredService<ScheduleStore>());
        services.AddSingleton<IRecentScheduleFires>(sp => sp.GetRequiredService<ScheduleStore>());
        return services;
    }
}
