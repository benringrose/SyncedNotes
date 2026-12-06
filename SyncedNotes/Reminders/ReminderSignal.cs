namespace SyncedNotes.Reminders;

/// <summary>
/// Wakes the <see cref="ReminderService"/> when a reminder is set or changed, so a reminder due sooner than the
/// one it is waiting for isn't delivered late. Waking it when nothing changed is harmless.
/// </summary>
public sealed class ReminderSignal
{
    private readonly Lock _lock = new();
    private TaskCompletionSource _next = NewSource();

    public void Wake()
    {
        TaskCompletionSource current;
        lock (_lock)
        {
            current = _next;
            _next = NewSource();
        }
        current.TrySetResult();
    }

    /// <summary>A task that completes the next time <see cref="Wake"/> is called.</summary>
    public Task WaitAsync()
    {
        lock (_lock)
        {
            return _next.Task;
        }
    }

    private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
