using JARVIS.Contracts.Interfaces;

namespace JARVIS.Understanding;

/// <summary>
/// IFC-UN-02 — IPlanProposalDraft
/// Produces a NON-AUTHORITATIVE draft plan skeleton for ActionableAmbiguous requests.
/// Used as a non-binding seed by AI Gateway (IFC-AG-03) to bias generation toward
/// locally-identified candidate capabilities. Never executed directly.
/// Interface Spec §2.4.
///
/// INVARIANT: Output always tagged IsNonAuthoritative = true.
///            Orchestration Kernel MUST NOT strip this tag when forwarding to IFC-AG-03.
/// INVARIANT: A draft plan can never itself be executed — only AI Gateway's validated
///            plan (post IFC-OK-02) can be.
/// </summary>
public sealed class PlanProposalDraft : IPlanProposalDraft
{
    public ActionPlan? DraftPlan(ClassificationResult classificationResult)
    {
        // Only produce a draft for actionable requests
        if (classificationResult.RequestType != RequestType.ActionableAmbiguous &&
            classificationResult.RequestType != RequestType.DeterministicCommand)
            return null;

        // For deterministic commands: produce a single-step draft with the matched capability
        if (classificationResult.RequestType == RequestType.DeterministicCommand &&
            classificationResult.IntentName is not null)
        {
            // The CapabilityId for a deterministic command is embedded in entities by the classifier
            // For the draft: produce a placeholder step referencing the matched capability
            return new ActionPlan
            {
                PlanId            = Guid.NewGuid().ToString("N")[..8],
                IsNonAuthoritative= true,   // MUST remain true — never stripped
                MaxStepBudget     = 1,
                TimeBudget        = TimeSpan.FromSeconds(5),
                Steps             = []      // Filled in by AI Gateway or Orchestration
            };
        }

        // For actionable ambiguous: empty draft — lets AI Gateway generate freely
        // but signals it should constrain to registered capabilities
        return new ActionPlan
        {
            PlanId            = Guid.NewGuid().ToString("N")[..8],
            IsNonAuthoritative= true,
            MaxStepBudget     = 5,
            TimeBudget        = TimeSpan.FromSeconds(30),
            Steps             = []
        };
    }
}
