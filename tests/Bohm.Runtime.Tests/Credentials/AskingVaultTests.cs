using Bohm.Runtime.Credentials;
using Bohm.Runtime.Host.Credentials;

namespace Bohm.Runtime.Tests.Credentials;

// A store that stops to ask the person, played by one whose calls wait for the test.
public sealed class AskingVaultTests
{
    private sealed class Store : ICredentialVault
    {
        private readonly MemoryCredentialVault _kept = new();
        public ManualResetEventSlim Answered { get; } = new(false);
        public Exception? Refusal { get; set; }
        public int Reads;

        public string? Read(string name)
        {
            Interlocked.Increment(ref Reads);
            if (name == "asked") Answered.Wait(TestContext.Current.CancellationToken);
            return Refusal is { } no ? throw no : _kept.Read(name);
        }

        public void Write(string name, string secret) => _kept.Write(name, secret);

        public void Delete(string name) => _kept.Delete(name);
    }

    [Fact]
    public async Task A_caller_is_told_the_store_is_asking_and_the_key_is_there_once_it_is_answered()
    {
        var store = new Store();
        store.Write("asked", "key");
        store.Write("other", "open");
        var vault = new AskingVault(store, TimeSpan.FromSeconds(1));

        // A screen that shows whether there is a key does not wait for the answer: with a patience of minutes it still comes back,
        // and a busy machine has all of that margin.
        var glanced = new Store();
        var unhurried = new AskingVault(glanced, TimeSpan.FromMinutes(5));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(unhurried.Holds("asked"));
        Assert.True(clock.Elapsed < TimeSpan.FromMinutes(1), clock.Elapsed.ToString());
        glanced.Answered.Set();

        Assert.Equal("vault-asking", Assert.Throws<VaultUnavailableException>(() => vault.Read("asked")).Reason);
        Assert.True(vault.Holds("asked"));
        Assert.Throws<VaultUnavailableException>(() => vault.Write("asked", "new"));
        Assert.Equal(1, store.Reads); // one question, however many ask meanwhile
        Assert.Equal("open", vault.Read("other"));

        store.Answered.Set();
        for (var i = 0; i < 200; i++)
        {
            try
            {
                Assert.Equal("key", vault.Read("asked"));
                return;
            }
            catch (VaultUnavailableException)
            {
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }
        }

        Assert.Fail("The key never came back after the answer.");
    }

    [Fact]
    public void A_refusal_is_told_as_one_and_asks_again_the_next_time()
    {
        var store = new Store { Refusal = new IOException("declined") };
        store.Write("key", "kept");
        var vault = new AskingVault(store, TimeSpan.FromSeconds(30));

        Assert.Equal("vault-refused", Assert.Throws<VaultUnavailableException>(() => vault.Read("key")).Reason);
        Assert.True(vault.Holds("key"));

        store.Refusal = null;
        Assert.Equal("kept", vault.Read("key"));
        Assert.False(vault.Holds("absent"));
    }
}
