namespace RimWise.Desktop.Services;

/// <summary>Serializes sorting work across all windows in this RimWise process.</summary>
internal static class SortingTaskCoordinator
{
    private static readonly object Gate = new();
    private static Lease? active;

    internal static bool TryStart(object owner, Action cancel, out Lease? lease, out ActiveTask? current)
    {
        lock (Gate)
        {
            if (active is null)
            {
                lease = active = new(owner, cancel);
                current = null;
                return true;
            }

            lease = null;
            current = new(active);
            return false;
        }
    }

    internal sealed class ActiveTask(Lease lease)
    {
        internal Task Completion => lease.Completion;
        internal void Cancel() => lease.Cancel();
    }

    internal sealed class Lease(object owner, Action cancel) : IDisposable
    {
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int disposed;
        internal Task Completion => completion.Task;
        internal void Cancel()
        {
            try { cancel(); }
            catch (Exception) { /* Cancellation must not let a second run bypass the active lease. */ }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            lock (Gate)
            {
                if (ReferenceEquals(active, this)) active = null;
            }
            completion.TrySetResult();
            GC.KeepAlive(owner);
        }
    }
}
