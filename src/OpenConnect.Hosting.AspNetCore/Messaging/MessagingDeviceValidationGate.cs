namespace OpenConnect.Hosting.AspNetCore.Messaging;

// A stuck provider keeps its permit until its scope can safely be disposed. Exhaustion fails closed.
internal sealed class MessagingDeviceValidationGate(int capacity)
{
    internal static MessagingDeviceValidationGate Shared { get; } = new(64);
    private readonly SemaphoreSlim _capacity = capacity > 0 ? new SemaphoreSlim(capacity, capacity) : throw new ArgumentOutOfRangeException(nameof(capacity));

    internal IDisposable? TryAcquire() => _capacity.Wait(0) ? new Lease(_capacity) : null;

    private sealed class Lease(SemaphoreSlim semaphore) : IDisposable
    {
        private SemaphoreSlim? _semaphore = semaphore;
        public void Dispose() => Interlocked.Exchange(ref _semaphore, null)?.Release();
    }
}
