using System.Diagnostics;
using System.Text;
using System.Text.Json.Serialization;

namespace Formlight.Execution.Processes;

/// <summary>Captured command output. An exit code is independent of the execution outcome.</summary>
public sealed record BashResult([property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? ExitCode,
    string Stdout, string Stderr, bool TimedOut, bool OutputTruncated);

internal sealed class BashRunner(ProjectWorkspace workspace, string bashPath, BashActivity activity, CancellationToken stopping,
    WorkspaceWriter? writer = null)
{
    private static readonly UTF8Encoding Utf8 = new(false);

    internal async Task<BashResult> RunAsync(string command, string workdir, int timeoutSeconds,
        CancellationToken cancellationToken, WorkspaceExecution? execution = null, BashCapture? capture = null)
    {
        if (string.IsNullOrWhiteSpace(command) || command.Contains('\0') || Utf8.GetByteCount(command) > 65536)
            throw new WorkspaceException("command must contain 1..65536 UTF-8 bytes and no NUL characters.");
        if (timeoutSeconds is < 1 or > 600)
            throw new WorkspaceException("timeout_seconds must be between 1 and 600.");

        using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopping);
        var progress = execution?.Progress;
        var invocation = new BashInvocation(progress?.Key.CallId ?? Guid.NewGuid(), workdir, command, false,
            Stopwatch.GetTimestamp(), progress?.Session);
        ProjectWorkspace.Mutation? lease = null;
        var startedAt = invocation.Since;
        var executed = false;
        BashResult? result = null;
        var cancelled = false;
        var failed = false;
        try
        {
            activity.Update(invocation);
            lease = await workspace.EnterMutationAsync(execution?.Target, writer, call.Token, progress);
            var start = ProcessGroup.CreateShell(bashPath, workspace.ResolveDirectory(workdir),
                """IFS= read -r -d '' script || exit 125; exec "$BASH" --noprofile --norc -c "$script" </dev/null""");
            lease.Writer.ConfigureShell(start);
            startedAt = Stopwatch.GetTimestamp();
            executed = true;
            progress?.Phase = CallPhase.Starting;
            // On Linux setsid itself can launch successfully even if Bash has disappeared.
            if (execution is not null && !BashExecutable.CanExecute(bashPath))
                throw new IOException("Bash is no longer executable.");
            result = await ExecuteAsync(start, invocation with { Since = startedAt }, timeoutSeconds, call.Token, progress, capture);
            if (result.ExitCode == 0)
                capture?.Collect(workspace);
            return result;
        }
        catch (OperationCanceledException) when (call.IsCancellationRequested)
        {
            cancelled = true;
            throw;
        }
        catch (Exception)
        {
            failed = true;
            throw;
        }
        finally
        {
            if (executed || cancelled)
            {
                var elapsed = Stopwatch.GetElapsedTime(startedAt);
                activity.Complete(invocation.Id, new BashCompletion(
                    invocation.Id, workdir, command, elapsed,
                    result?.ExitCode, result?.TimedOut ?? false, cancelled, failed, DateTimeOffset.Now, invocation.Session));
            }
            else
            {
                activity.Remove(invocation.Id);
            }
            lease?.Dispose();
        }
    }

    private async Task<BashResult> ExecuteAsync(ProcessStartInfo start, BashInvocation invocation, int timeoutSeconds,
        CancellationToken cancellationToken, CallProgress? progress, BashCapture? capture)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        using var process = ProcessGroup.Start(start);
        progress?.Cleanup = ProcessCleanup.Unconfirmed;
        using var drain = new CancellationTokenSource();
        var stdout = ProcessOutput.CaptureAsync(process.StandardOutput, drain.Token, capture, standardError: false);
        var stderr = ProcessOutput.CaptureAsync(process.StandardError, drain.Token, capture, standardError: true);
        int? exitCode = null;
        try
        {
            process.Attach();
            progress?.Phase = CallPhase.Running;
            activity.Update(invocation with { Running = true, Since = Stopwatch.GetTimestamp() });
            // Only the bootstrap has started. One NUL-terminated frame releases the actual command.
            await process.StandardInput.BaseStream.WriteAsync(Utf8.GetBytes(invocation.Command + '\0'), deadline.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(deadline.Token);
            exitCode = process.ExitCode;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            // Preserve partial output on timeout. Caller and host cancellation propagate after cleanup.
        }
        finally
        {
            progress?.Phase = CallPhase.CleaningUp;
            process.Terminate();
            var cleanupLimit = TimeSpan.FromSeconds(5);
            drain.CancelAfter(cleanupLimit);
            try
            {
                await Task.WhenAll(stdout, stderr, process.WaitForExitAsync()).WaitAsync(cleanupLimit);
                progress?.Cleanup = ProcessCleanup.Complete;
            }
            catch (OperationCanceledException) when (drain.IsCancellationRequested)
            {
                throw new TimeoutException("Bash output pipes did not close after process cleanup.");
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var (output, outputTruncated) = await stdout;
        var (error, errorTruncated) = await stderr;
        return new BashResult(exitCode, output, error, exitCode is null, outputTruncated || errorTruncated);
    }
}
