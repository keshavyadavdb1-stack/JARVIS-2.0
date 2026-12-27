using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JARVIS.WorkflowRuntime;

public static class WorkflowRuntimeModule
{
    public static IServiceCollection AddWorkflowRuntime(this IServiceCollection services)
    {
        services.AddSingleton<IWorkflowDefinitionCatalog, InMemoryWorkflowDefinitionCatalog>();
        services.AddSingleton<IWorkflowExecution>(sp => new WorkflowExecutionEngine(
            sp.GetRequiredService<JarvisDatabase>(),
            sp.GetRequiredService<IWorkflowDefinitionCatalog>(),
            sp.GetRequiredService<IAuthorizeExecution>(),
            sp.GetRequiredService<IInvokeCapability>(),
            sp.GetRequiredService<IEventBus>(),
            sp.GetRequiredService<ILogger<WorkflowExecutionEngine>>()));
        return services;
    }
}
