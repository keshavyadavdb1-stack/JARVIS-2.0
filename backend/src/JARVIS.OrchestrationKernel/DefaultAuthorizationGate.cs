using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using Microsoft.Extensions.Logging;

namespace JARVIS.OrchestrationKernel;

/// <summary>
/// Default authorization gate implementation.
/// In attended mode: grants if risk < Critical. In unattended: only grants Low/Medium.
/// Verifies plan fingerprint to prevent post-approval modifications.
/// </summary>
internal sealed class DefaultAuthorizationGate : IAuthorizationGate
{
    private readonly ILogger<DefaultAuthorizationGate> _logger;
    private readonly ICapabilityRegistry _capabilityRegistry;
    private readonly IAuthorizeExecution _policy;

    public DefaultAuthorizationGate(
        ILogger<DefaultAuthorizationGate> logger,
        ICapabilityRegistry capabilityRegistry,
        IAuthorizeExecution policy)
    {
        _logger = logger;
        _capabilityRegistry = capabilityRegistry;
        _policy = policy;
    }

    /// <summary>
    /// Plan-level evaluation. Risk is decided by the ONE canonical policy (IAuthorizeExecution),
    /// never by a second risk opinion held here. This gate's own job is plan integrity only:
    /// verify that an approved fingerprint still describes the plan about to run.
    ///
    /// A step is granted only if the canonical policy, asked with the step's REAL execution
    /// context, would not deny it and would not require a confirmation the plan prompt already
    /// covered. Returning step INDICES binds the grant to a specific step, not to a capability id
    /// shared by several steps.
    /// </summary>
    public Task<AuthorizationResult> RequestAsync(PlanAuthorizationRequest request, CancellationToken ct = default)
    {
        _logger.LogInformation("[AuthorizationGate] Evaluating plan {PlanId}, risk={Risk}, attended={Attended}, preApproved={PreApproved}",
            request.PlanId, request.RiskTier, request.IsAttended, request.PlanPreApproved);

        // Plan integrity: if the plan was pre-approved, it must still be the approved plan.
        if (request.PlanPreApproved &&
            !PlanFingerprint.Verify(request.Plan, _capabilityRegistry, request.ApprovedPlanFingerprint))
        {
            _logger.LogWarning("[AuthorizationGate] Plan fingerprint mismatch for {PlanId}. Plan modified after approval.", request.PlanId);
            return Task.FromResult(new AuthorizationResult
            {
                Granted = false,
                Reason = "Plan modified after approval. Fresh authorization required.",
                GrantedSteps = Array.Empty<string>(),
                DeniedSteps = AllIndices(request.Steps.Count)
            });
        }

        var grantedIndices = new List<string>();
        var deniedIndices = new List<string>();

        for (var i = 0; i < request.Steps.Count; i++)
        {
            if (i < request.Plan.Steps.Count &&
                (request.Plan.Steps[i].InputBindings.Count > 0 || request.Plan.Steps[i].ForEach is not null))
            {
                // These arguments do not exist until execution. Require the step's
                // own policy decision with the resolved arguments.
                continue;
            }
            var step = request.Steps[i];
            var decision = _policy.Authorize(new AuthorizationRequest
            {
                CapabilityId             = step.CapabilityId,
                Arguments                = step.Arguments,
                RequestingModuleIdentity = ModuleIdentity.OrchestrationKernel,
                CorrelationId            = request.CorrelationId,
                IsAttendedSession        = request.IsAttended,
                SessionId                = request.SessionId
            });

            // An attended step can obtain its own confirmation during execution or use
            // explicit approval of the exact plan. A policy denial cannot be overridden.
            var granted = decision.Outcome == AuthorizationOutcome.Authorized ||
                          (decision.Outcome == AuthorizationOutcome.RequiresConfirmation && request.IsAttended);

            if (granted) grantedIndices.Add(i.ToString());
            else         deniedIndices.Add(i.ToString());
        }

        var allGranted = deniedIndices.Count == 0;
        return Task.FromResult(new AuthorizationResult
        {
            Granted      = allGranted,
            Reason       = allGranted ? null : $"Denied steps: {string.Join(", ", deniedIndices)}",
            GrantedSteps = grantedIndices,
            DeniedSteps  = deniedIndices
        });
    }

    private static IReadOnlyList<string> AllIndices(int count) =>
        Enumerable.Range(0, count).Select(i => i.ToString()).ToList();
}
