using System.Threading;

namespace NAPS2.Scan;

/// <summary>
/// Asks the scanner to stop taking sheets from the feeder while a scan is in progress (see ScanOptions.FeederStop).
/// <para/>
/// Unlike cancelling, this doesn't abort anything: the sheets that already went through are still transferred and the scan
/// then ends normally, with the remaining sheets left in the feeder. Some devices stop responding until they're restarted
/// if a scan is cancelled halfway through the stack.
/// <para/>
/// Each instance is used for a single scan.
/// </summary>
public class FeederStop
{
    private readonly CancellationTokenSource _requested = new();
    private readonly TaskCompletionSource<FeederStopResult> _result =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Whether the feeder has been asked to stop.
    /// </summary>
    public bool IsRequested => _requested.IsCancellationRequested;

    /// <summary>
    /// Asks the feeder to stop. With TWAIN the driver can only be asked between two images, so the answer may take as long
    /// as a page does.
    /// </summary>
    /// <returns>Whether the driver stopped the feeder. If not, the scan continues as usual.</returns>
    public Task<FeederStopResult> Request()
    {
        _requested.Cancel();
        return _result.Task;
    }

    internal CancellationToken Requested => _requested.Token;

    internal bool IsAnswered => _result.Task.IsCompleted;

    internal void Answer(bool stopped, string? detail = null) =>
        _result.TrySetResult(new FeederStopResult(stopped, detail));
}

/// <summary>
/// The driver's answer to FeederStop.Request.
/// </summary>
/// <param name="Stopped">
/// Whether the driver accepted to stop the feeder. False if it's not supported or the scan had already ended.
/// </param>
/// <param name="Detail">Technical detail of the answer, for diagnosing the driver.</param>
public record FeederStopResult(bool Stopped, string? Detail);
