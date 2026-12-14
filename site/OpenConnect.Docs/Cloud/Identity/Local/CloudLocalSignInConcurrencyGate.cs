namespace OpenConnect.Docs.Cloud;

/// <summary>
/// Global in-process concurrency gate for local sign-in. It bounds the number of simultaneous
/// password verifications so the per-client rate limit cannot be bypassed with many clients.
/// </summary>
public sealed class CloudLocalSignInConcurrencyGate : IDisposable
{
    private const int DefaultPermits = 8;
    private readonly SemaphoreSlim _gate;

    public CloudLocalSignInConcurrencyGate()
        : this(DefaultPermits)
    {
    }

    public CloudLocalSignInConcurrencyGate(int permits)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(permits, 1);
        _gate = new SemaphoreSlim(permits, permits);
    }

    public bool TryEnter() => _gate.Wait(0);

    public void Exit() => _gate.Release();

    public void Dispose() => _gate.Dispose();
}
