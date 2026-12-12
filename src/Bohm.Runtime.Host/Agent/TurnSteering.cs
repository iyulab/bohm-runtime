using System.Collections.Concurrent;
using IronHive.Agent.Loop;
using Microsoft.Extensions.AI;

namespace Bohm.Runtime.Host.Agent;

/// <summary>
/// What the person adds to a question while its turn runs («also look at X»), for the one model request running now
/// (<see cref="IAgentLoop.Steer"/>). The host's tools have no implementation here, so a request ends at the first tool call
/// and the host runs it: a message that comes while the model writes its answer is applied in this request (the model
/// answers it in another round), and one that comes while the model writes tool calls is accepted but not applied before the
/// request ends — it is reported as carried, and the host sends it after the tool results (<see cref="Message"/>), where the
/// next request starts with it. Nothing accepted is dropped: what was not applied is reported by <see cref="End"/>.
/// </summary>
internal sealed class TurnSteering
{
    /// <summary>The property that carries a message's id, given by the host, on the user message it becomes.</summary>
    internal const string IdProperty = "bohm.steer";

    private readonly Lock _gate = new();
    private readonly List<string> _accepted = [];
    private readonly HashSet<string> _applied = new(StringComparer.Ordinal);
    private IAgentLoop? _loop;
    private bool _ended;

    /// <summary>The person's message <paramref name="text"/>, named <paramref name="id"/>, as the user message the model reads.</summary>
    internal static ChatMessage Message(string id, string text) => new(ChatRole.User, text) { AdditionalProperties = new() { [IdProperty] = id } };

    /// <summary>The id the host gave <paramref name="message"/>, or <see langword="null"/> for a message that was not added while a turn ran.</summary>
    internal static string? IdOf(ChatMessage message) =>
        message.AdditionalProperties?.TryGetValue(IdProperty, out var id) == true ? id as string : null;

    /// <summary>The request about to run is <paramref name="loop"/>'s: messages go to it from now on.</summary>
    internal void Attach(IAgentLoop loop)
    {
        lock (_gate) _loop = loop;
    }

    /// <summary>The request ended: until the next one is attached, a message is not accepted (the host sends it with the next).</summary>
    internal void Detach()
    {
        lock (_gate) _loop = null;
    }

    /// <summary>
    /// Gives the running request the person's message. <see langword="false"/> when no request is running or the one running can
    /// no longer take it — the host sends it at the head of the next request.
    /// </summary>
    public bool Steer(string id, string text)
    {
        lock (_gate)
        {
            if (_ended || _loop is null || !_loop.Steer(Message(id, text))) return false;
            _accepted.Add(id);
            return true;
        }
    }

    /// <summary>The request applied <paramref name="message"/> (<see cref="AgentResponseChunk.SteerApplied"/>): its id.</summary>
    internal string? Applied(ChatMessage message)
    {
        var id = IdOf(message);
        if (id is not null)
        {
            lock (_gate) _applied.Add(id);
        }

        return id;
    }

    /// <summary>The turn is over: no message is accepted any more, and the ids of those accepted but not applied are returned.</summary>
    internal IReadOnlyList<string> End()
    {
        lock (_gate)
        {
            _ended = true;
            _loop = null;
            return [.. _accepted.Where(id => !_applied.Contains(id))];
        }
    }
}

/// <summary>The turns running now, by the id the host gave each, so a message the person adds reaches the right one.</summary>
internal sealed class RunningTurns
{
    private readonly ConcurrentDictionary<string, TurnSteering> _running = new(StringComparer.Ordinal);

    /// <summary>A turn named <paramref name="id"/> starts; a turn of the same name still running is left to end on its own.</summary>
    public TurnSteering Begin(string id)
    {
        var steering = new TurnSteering();
        _running[id] = steering;
        return steering;
    }

    /// <summary>The turn named <paramref name="id"/> ended — unless another took the name since.</summary>
    public void End(string id, TurnSteering steering) => _running.TryRemove(KeyValuePair.Create(id, steering));

    /// <summary>Gives the turn named <paramref name="turn"/> the person's message; <see langword="false"/> when it is not running or cannot take it now.</summary>
    public bool Steer(string turn, string id, string text) => _running.TryGetValue(turn, out var steering) && steering.Steer(id, text);
}
