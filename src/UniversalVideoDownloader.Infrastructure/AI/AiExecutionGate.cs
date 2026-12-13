namespace UniversalVideoDownloader.Infrastructure.AI;

/// <summary>
/// Serializes local AI inference jobs to 1 concurrent job at a time so heavy models
/// (Whisper, ONNX DirectML, Real-ESRGAN Vulkan, DeepFilterNet) never starve RAM or VRAM.
/// </summary>
public sealed class AiExecutionGate : IDisposable
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    public async Task<IDisposable> AcquireAsync(CancellationToken cancellationToken = default)
    {
        await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Releaser(_semaphore);
    }

    public void Dispose()
    {
        _semaphore.Dispose();
    }

    private sealed class Releaser : IDisposable
    {
        private SemaphoreSlim? _sem;
        public Releaser(SemaphoreSlim sem) => _sem = sem;

        public void Dispose()
        {
            var s = Interlocked.Exchange(ref _sem, null);
            s?.Release();
        }
    }
}
