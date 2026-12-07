using Bohm.Runtime.Credentials;

namespace Bohm.Runtime.Host.Credentials;

/// <summary>A key is kept, but the store it is kept in did not hand it over — which is for the person to settle, so a refusal says which.</summary>
internal sealed class VaultUnavailableException : IOException
{
    private VaultUnavailableException(string reason, string message, Exception? inner = null) : base(message, inner) => Reason = reason;

    /// <summary>The reason a refusal carries: <c>vault-asking</c> or <c>vault-refused</c>.</summary>
    public string Reason { get; }

    /// <summary>The store is asking the person, and they have not answered yet.</summary>
    public static VaultUnavailableException Asking() =>
        new("vault-asking", "This computer is asking whether Bohm may use a saved key. Answer it, then try again.");

    /// <summary>The person said no, or the store is locked.</summary>
    public static VaultUnavailableException Refused(IOException why) =>
        new("vault-refused", "This computer did not let Bohm use a saved key. Try again and allow it, or connect the key again.", why);
}

/// <summary>
/// A store that may stop to ask the person before it answers, as the macOS keychain does for an item another program
/// made. The call into it then lasts as long as the question stands, and cannot be taken back — so it runs on a thread of
/// its own, and a caller waits <paramref name="patience"/> for it and is then told why there is no answer
/// (<see cref="VaultUnavailableException"/>). The question stays: it is not asked a second time while it is open, and once it is
/// answered the next caller has the key.
/// </summary>
internal class AskingVault(ICredentialVault store, TimeSpan patience) : ICredentialVault
{
    // Whether there is a key is asked to draw a screen, which does not wait for the person's answer.
    private static readonly TimeSpan Glance = TimeSpan.FromMilliseconds(300);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Call> _open = new(StringComparer.Ordinal);

    /// <summary>One call into the store. <see cref="Late"/>: someone already waited for it in vain.</summary>
    private sealed class Call(bool reads)
    {
        public bool Reads { get; } = reads;
        public TaskCompletionSource<string?> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Late { get; set; }
    }

    /// <inheritdoc />
    public string? Read(string name) => Ask(name, reads: true, () => store.Read(name), patience);

    /// <summary>Whether a secret is kept under <paramref name="name"/>: one the store is slow to hand over is, so this answers at once.</summary>
    public bool Holds(string name)
    {
        try
        {
            return !string.IsNullOrEmpty(Ask(name, reads: true, () => store.Read(name), patience < Glance ? patience : Glance, gaveUp: false));
        }
        catch (VaultUnavailableException)
        {
            return true;
        }
    }

    /// <inheritdoc />
    public void Write(string name, string secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        Ask(name, reads: false, () => { store.Write(name, secret); return null; }, patience);
    }

    /// <inheritdoc />
    public void Delete(string name) => Ask(name, reads: false, () => { store.Delete(name); return null; }, patience);

    private string? Ask(string name, bool reads, Func<string?> run, TimeSpan wait, bool gaveUp = true)
    {
        var until = Environment.TickCount64 + (long)wait.TotalMilliseconds;
        while (true)
        {
            Call call;
            bool mine;
            lock (_lock)
            {
                if (_open.TryGetValue(name, out var open))
                {
                    // Its question has stood for longer than anyone waits: say so at once, rather than hold every caller as long again.
                    if (open.Late) throw VaultUnavailableException.Asking();
                    // A read under way answers every reader; a change waits for what is under way, then goes itself.
                    (call, mine) = (open, reads && open.Reads);
                }
                else
                {
                    (call, mine) = (_open[name] = new Call(reads), true);
                    new Thread(() => Run(name, call, run)) { IsBackground = true, Name = "credential store" }.Start();
                }
            }

            if (Task.WaitAny([call.Done.Task], (int)Math.Max(0, until - Environment.TickCount64)) < 0)
            {
                if (gaveUp) lock (_lock) call.Late = true;
                throw VaultUnavailableException.Asking();
            }

            if (mine) return call.Done.Task.GetAwaiter().GetResult();
        }
    }

    private void Run(string name, Call call, Func<string?> run)
    {
        string? secret = null;
        Exception? failure = null;
        try
        {
            secret = run();
        }
        catch (Exception e)
        {
            failure = e is IOException refused ? VaultUnavailableException.Refused(refused) : e;
        }

        // Closed before it is told, so whoever it is told to finds the way free for the next call.
        lock (_lock) _open.Remove(name);
        if (failure is null) call.Done.SetResult(secret);
        else call.Done.SetException(failure);
        _ = call.Done.Task.Exception; // seen: nobody may be waiting any more
    }
}

internal static class CredentialVaultExtensions
{
    /// <summary>Whether a secret is kept under <paramref name="name"/>. One the store asks about or refuses is: there is a key to ask about.</summary>
    public static bool Holds(this ICredentialVault vault, string name)
    {
        if (vault is AskingVault asking) return asking.Holds(name);
        try
        {
            return !string.IsNullOrEmpty(vault.Read(name));
        }
        catch (VaultUnavailableException)
        {
            return true;
        }
    }
}
