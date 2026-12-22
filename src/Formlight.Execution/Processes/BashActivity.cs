using System.Diagnostics;

namespace Formlight.Execution.Processes;

/// <summary>A live Bash invocation and the monotonic start of its current phase.</summary>
public sealed record BashInvocation(Guid Id, string Workdir, string Command, bool Running, long Since, SessionDisplay? Session)
{
    /// <summary>Time spent waiting or executing.</summary>
    public TimeSpan Elapsed => Stopwatch.GetElapsedTime(Since);
}

/// <summary>The most recently finished Bash call retained in memory for local inspection.</summary>
public sealed record BashCompletion(Guid Id, string Workdir, string Command, TimeSpan Elapsed,
    int? ExitCode, bool TimedOut, bool Cancelled, bool Failed, DateTimeOffset FinishedAt, SessionDisplay? Session);

/// <summary>Transient calls belonging to one run, available to the local management host.</summary>
public sealed class BashActivity
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, BashInvocation> _calls = [];

    /// <summary>Raised after a call enters, changes phase or leaves.</summary>
    public event Action? Changed;

    /// <summary>Returns the most recently completed call for this run, if any.</summary>
    public BashCompletion? LastCompleted
    {
        get
        {
            lock (_gate)
                return field;
        }
        private set;
    }

    /// <summary>Returns the calls currently waiting for the workspace or executing.</summary>
    public IReadOnlyList<BashInvocation> GetCalls()
    {
        lock (_gate)
            return [.. _calls.Values];
    }

    internal void Update(BashInvocation call)
    {
        lock (_gate)
            _calls[call.Id] = call;
        NotifyChanged();
    }

    internal void Complete(Guid id, BashCompletion completion)
    {
        lock (_gate)
        {
            _calls.Remove(id);
            LastCompleted = completion;
        }
        NotifyChanged();
    }

    internal void Remove(Guid id)
    {
        lock (_gate)
            _calls.Remove(id);
        NotifyChanged();
    }

    private void NotifyChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception)
        {
            // A management observer must not interrupt a command or prevent workspace cleanup.
        }
    }
}
