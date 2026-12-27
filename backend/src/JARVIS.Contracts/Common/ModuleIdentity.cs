namespace JARVIS.Contracts.Common;

/// <summary>
/// Well-known module identities. Used in AuthorizationToken binding and IPC authentication.
/// Matches the 14 authoritative modules from canonical spec §5.3.
/// </summary>
public static class ModuleIdentity
{
    public const string ProductShell           = "JARVIS.Shell";
    public const string InteractionAndSession  = "JARVIS.InteractionAndSession";
    public const string VoiceRuntime           = "JARVIS.VoiceRuntime";
    public const string Understanding          = "JARVIS.Understanding";
    public const string OrchestrationKernel    = "JARVIS.OrchestrationKernel";
    public const string PolicyAndTrust         = "JARVIS.PolicyAndTrust";
    public const string CapabilityPlatform     = "JARVIS.CapabilityPlatform";
    public const string AIGateway              = "JARVIS.AIGateway";
    public const string ContextService         = "JARVIS.ContextService";
    public const string MemoryAndKnowledge     = "JARVIS.MemoryAndKnowledge";
    public const string Scheduling             = "JARVIS.Scheduling";
    public const string WorkflowRuntime        = "JARVIS.WorkflowRuntime";
    public const string PluginPlatform         = "JARVIS.PluginPlatform";
    public const string Infrastructure         = "JARVIS.Infrastructure";
}
