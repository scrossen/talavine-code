using SwarmCore.Agent.Interactions;
using SwarmCore.Agent.Runtime;

namespace SwarmCore.Coding.Interaction;

/// <summary>
/// Host-neutral <see cref="IUserQuestionBroker"/> implemented over <see cref="IInteractionRequestService"/>
/// so <c>user.ask</c> works seamlessly across any SwarmCore host that supports the shared interaction ledger.
/// Unattended turns return <see cref="UserAnswer.NoOne"/> without blocking.
/// </summary>
public sealed class InteractionUserQuestionBroker(
    IInteractionRequestService interactions,
    ICurrentTurnContextAccessor? turnContext = null) : IUserQuestionBroker
{
    public async Task<UserAnswer> AskAsync(UserQuestionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (turnContext?.Current is { UnattendedAgentTurn: true })
            return UserAnswer.NoOne;

        var choices = request.Options
            .Select((opt, idx) => new InteractionChoice($"opt_{idx}", opt.Label, opt.Description))
            .ToArray();

        var formFields = request.AllowFreeText
            ? new[] { new InteractionFormField("answer", "Your answer", "text", Required: choices.Length == 0) }
            : Array.Empty<InteractionFormField>();

        var prompt = string.IsNullOrWhiteSpace(request.Context)
            ? request.Question
            : request.Question + "\n\n" + request.Context;

        var created = await interactions.CreateAsync(new InteractionRequestCreate
        {
            PartitionKey = interactions.PartitionKey,
            CallerRequestId = "user.ask:" + Guid.NewGuid().ToString("N"),
            Kind = InteractionRequestKind.Clarification,
            IsBlocking = true,
            Title = "Question from Assistant",
            Prompt = prompt,
            ThreadId = request.ConversationId,
            TurnId = turnContext?.Current?.TurnId,
            AgentId = turnContext?.Current?.ActingAgentId,
            OwnerKind = "user-question",
            OwnerId = request.ConversationId,
            Choices = choices,
            FormFields = formFields,
        }, ct).ConfigureAwait(false);

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = await interactions.GetAsync(created.InteractionId, ct).ConfigureAwait(false);
            if (snapshot is null) return UserAnswer.Declined;

            if (snapshot.State != InteractionRequestState.Pending)
            {
                var resolution = snapshot.Resolution;
                if (resolution is null || resolution.Kind is InteractionResolutionKind.Cancelled or InteractionResolutionKind.Denied or InteractionResolutionKind.Superseded)
                    return UserAnswer.Declined;

                var selected = new List<string>();
                if (!string.IsNullOrWhiteSpace(resolution.ChoiceId))
                {
                    var match = choices.FirstOrDefault(c => string.Equals(c.Id, resolution.ChoiceId, StringComparison.Ordinal));
                    selected.Add(match?.Label ?? resolution.ChoiceId);
                }

                string? freeText = null;
                if (resolution.Values.TryGetValue("answer", out var fieldVal) && !string.IsNullOrWhiteSpace(fieldVal))
                    freeText = fieldVal;
                else if (!string.IsNullOrWhiteSpace(resolution.Message))
                    freeText = resolution.Message;

                return UserAnswer.From(freeText, selected);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
        }
    }
}
