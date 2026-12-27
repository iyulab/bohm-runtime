using Microsoft.Extensions.AI;

namespace Bohm.Runtime.Host.Llm;

/// <summary>
/// The model the person already chose for the runtime's own work, answering an application whose provider has no key when neither
/// the organization's server nor a model on this computer does: the one their questions go to (<see cref="AgentModel"/>), otherwise
/// the one that writes applications (<see cref="EditModel"/>). Only a choice that can be asked now counts — a provider that is
/// merely on the list was not chosen for anything, and a Bohm account is not spent by an application.
/// </summary>
internal sealed class PersonsModel(AgentModel questions, EditModel changes)
{
    /// <summary>The choice that answers, or <see langword="null"/> when the person made none that can be asked.</summary>
    private ProviderChoice? Choice => CanAnswer(questions) ? questions : CanAnswer(changes) ? changes : null;

    /// <summary>Whether a model the person chose can answer an application.</summary>
    public bool Configured => Choice is not null;

    private static bool CanAnswer(ProviderChoice choice) =>
        choice.Chosen is { } chosen && chosen.Provider != CloudAccount.ProviderId && choice.Missing is null;

    /// <summary>The model, ready to be asked, or <see langword="null"/> when there is none.</summary>
    public async Task<ChosenEditModel?> GetAsync(CancellationToken cancellationToken) =>
        Choice is { } choice ? await choice.GetAsync(cancellationToken).ConfigureAwait(false) : null;

    /// <summary>
    /// Fits a request written for another provider's model to this one. Sampling values were tuned for the model the application names,
    /// and some models refuse any but their own; how much to think is only said to a model known to think.
    /// </summary>
    public static void Fit(ChatOptions options, ChosenEditModel model)
    {
        options.Temperature = options.TopP = options.FrequencyPenalty = options.PresencePenalty = null;
        options.TopK = null;
        options.Seed = null;
        if (!ModelLimits.Of(model.Client, model.Limits).ThinksOn(model.OnThisComputer)) options.Reasoning = null;
    }
}
