namespace JARVIS.Contracts.Capabilities;

/// <summary>
/// Describes the argument contract a capability's handler actually accepts, so that
/// AI-produced arguments (intent classification, planning) use the real names and types.
/// Read-only; grants no execution access.
/// </summary>
public interface ICapabilityArgumentSchemaProvider
{
    /// <summary>
    /// Compact schema such as <c>{oldPath*: string, newPath*: string}</c> (<c>*</c> = required),
    /// or null when the capability has no registered handler or takes no typed arguments.
    /// </summary>
    string? DescribeArguments(CapabilityId capabilityId);
    Type? GetArgumentType(CapabilityId capabilityId) => null;
    string? DescribeOutput(Type? outputType) => null;
}
