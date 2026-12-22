namespace Formlight.Execution;

/// <summary>Asynchronous acquisition with scoped release for host and engine state transitions.</summary>
public static class SemaphoreSlimExtensions
{
    /// <summary>Waits for a slot and returns the scope that releases it.</summary>
    public static async ValueTask<Lease> EnterAsync(this SemaphoreSlim semaphore, CancellationToken token = default)
    {
        await semaphore.WaitAsync(token).ConfigureAwait(false);
        return new Lease(semaphore);
    }

    /// <summary>A single acquisition. Dispose once after the protected operation.</summary>
    public readonly struct Lease : IDisposable
    {
        private readonly SemaphoreSlim _semaphore;

        internal Lease(SemaphoreSlim semaphore)
        {
            _semaphore = semaphore;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            _semaphore.Release();
        }
    }
}
