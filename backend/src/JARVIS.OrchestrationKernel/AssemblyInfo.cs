using System.Runtime.CompilerServices;

// Test assemblies need access to internal types (TurnOrchestrator, ActionPlanValidator)
// to drive the turn state machine with faked ports.
[assembly: InternalsVisibleTo("JARVIS.OrchestrationKernel.Tests")]
