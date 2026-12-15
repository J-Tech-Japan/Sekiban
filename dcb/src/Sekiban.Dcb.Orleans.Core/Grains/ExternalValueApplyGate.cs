namespace Sekiban.Dcb.Orleans.Grains;

// Only value-using hosts allocate this gate. A catch-up lease spans bookkeeping and completion,
// temporarily yielding the gate while materializing a store read.
internal sealed class ExternalValueApplyGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal Lease? TryEnter() => _gate.Wait(0) ? new Lease(_gate) : null;

    internal async ValueTask<Lease?> EnterAsync()
    {
        await _gate.WaitAsync();
        return new Lease(_gate);
    }

    internal sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        internal void YieldForRead() => gate.Release();
        internal Task ResumeAsync() => gate.WaitAsync();
        public void Dispose() => gate.Release();
    }
}
