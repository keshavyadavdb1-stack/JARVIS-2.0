using System.Runtime.CompilerServices;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.EventBus;
using JARVIS.InteractionAndSession;
using JARVIS.Understanding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.Integration.Tests;

public sealed class PartialTurnLifecycleTests
{
    [Theory]
    [InlineData(InputModality.Text, TurnIngress.TrustedInteractive, true)]
    [InlineData(InputModality.Voice, TurnIngress.TrustedInteractive, true)]
    [InlineData(InputModality.Text, TurnIngress.Programmatic, false)]
    [InlineData(InputModality.Voice, TurnIngress.Programmatic, false)]
    [InlineData(InputModality.Scheduled, TurnIngress.Programmatic, false)]
    public async Task PartialSuccessRetainsItsReplyAndAttendanceComesFromIngress(
        InputModality modality, TurnIngress ingress, bool expectedAttended)
    {
        using var provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IEventBus, InProcessEventBus>()
            .AddSingleton<IRequestClassifier>(new RequestClassifier(NullLogger<RequestClassifier>.Instance))
            .AddSingleton<IOrchestrateTurn>(new PartialOrchestrator(expectedAttended))
            .AddInteractionAndSession()
            .BuildServiceProvider();
        var session = await provider.GetRequiredService<ISessionManager>().CreateSessionAsync(InputModality.Text);
        var outcomes = new List<TurnOutcome>();
        await foreach (var update in provider.GetRequiredService<ITurnLifecycle>().ExecuteTurnAsync(new TurnInput
        {
            Text = "example", Modality = modality, SessionId = session.SessionId,
            SubmittedAt = DateTimeOffset.UtcNow, CorrelationId = CorrelationId.New()
        }, ingress))
            if (update.FinalOutcome is { } outcome)
                outcomes.Add(outcome);

        var result = Assert.Single(outcomes);
        Assert.Equal(TurnOutcomeKind.PartialSuccess, result.Kind);
        Assert.Equal("The first action finished. The second was skipped.", result.AssistantText);
    }

    private sealed class PartialOrchestrator(bool expectedAttended) : IOrchestrateTurn
    {
        public async IAsyncEnumerable<TurnStateUpdate> OrchestrateAsync(ClassifiedRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Assert.Equal(expectedAttended, request.IsAttendedSession);
            await Task.CompletedTask;
            yield return new TurnStateUpdate
            {
                State = TurnState.PartialSuccess, CorrelationId = request.CorrelationId,
                Timestamp = DateTimeOffset.UtcNow,
                FinalOutcome = new TurnOutcome
                {
                    Kind = TurnOutcomeKind.PartialSuccess, CorrelationId = request.CorrelationId,
                    AssistantText = "The first action finished. The second was skipped."
                }
            };
        }
    }
}
