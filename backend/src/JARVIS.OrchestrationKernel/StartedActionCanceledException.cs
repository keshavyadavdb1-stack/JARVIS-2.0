namespace JARVIS.OrchestrationKernel;

/// <summary>A cancelled turn whose last action had already changed something; the message is for the user.</summary>
internal sealed class StartedActionCanceledException(string message, CancellationToken token)
    : OperationCanceledException(message, token);
