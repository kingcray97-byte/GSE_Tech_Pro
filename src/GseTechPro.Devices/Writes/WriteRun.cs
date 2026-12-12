using GseTechPro.Core.Contracts;

namespace GseTechPro.Devices.Writes;

/// <summary>
/// Watchdog for one function that keeps running on the ECU (actuator test, or a routine with a time limit, ADR-017 §4).
/// It keeps the diagnostic session open and always ends the run with the record's stop request: at the time limit, on
/// request, when the ECU stops answering, or when the app or the connection goes away. The stop request needs no
/// approval: handing control back to the ECU is the safe direction.
/// </summary>
internal sealed class WriteRun
{
    private const int StopAttempts = 3;
    private const int MaxMissedAnswers = 3;

    private readonly IVehicleWriteTransport _transport;
    private readonly byte[] _stop;
    private readonly WriteSessionOptions _options;
    private readonly Action<WriteRunEnd> _ended;
    private readonly CancellationTokenSource _endNow = new();
    private readonly TimeSpan _limit;
    private readonly long _started;
    private readonly Task<WriteRunEnd> _task;
    private string? _reason;

    /// <param name="started">Timestamp taken before the start request went out, so the limit covers the request too.</param>
    /// <param name="ended">Called once with the result (writes the audit line).</param>
    public WriteRun(
        string id, IVehicleWriteTransport transport, byte[] stop, int maxDurationSeconds, long started,
        WriteSessionOptions options, Action<WriteRunEnd> ended)
    {
        Id = id;
        _transport = transport;
        _stop = stop;
        _limit = TimeSpan.FromSeconds(maxDurationSeconds);
        _started = started;
        _options = options;
        _ended = ended;
        _task = Task.Run(RunAsync);
    }

    public string Id { get; }

    public bool IsRunning => !_task.IsCompleted;

    public WriteRunStatus Status => _task.IsCompletedSuccessfully
        ? new WriteRunStatus { End = _task.Result }
        : new WriteRunStatus { SecondsLeft = (int)Math.Ceiling(Math.Max(0, Remaining.TotalSeconds)) };

    private TimeSpan Remaining => _limit - _options.Time.GetElapsedTime(_started);

    /// <summary>Ends the run (or returns how it already ended).</summary>
    public Task<WriteRunEnd> EndAsync(string reason)
    {
        Interlocked.CompareExchange(ref _reason, reason, null);
        _endNow.Cancel();
        return _task;
    }

    private async Task<WriteRunEnd> RunAsync()
    {
        var reason = WriteEndReasons.NoContact;
        try
        {
            reason = await WaitForEndAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Host32] Watchdog error, ending the run: {ex.Message}");
        }

        var end = await StopAsync(_transport, _stop, reason, _options).ConfigureAwait(false);
        _ended(end);
        return end;
    }

    private async Task<string> WaitForEndAsync()
    {
        var missed = 0;
        while (true)
        {
            var wait = Remaining < _options.KeepAliveInterval ? Remaining : _options.KeepAliveInterval;
            if (wait > TimeSpan.Zero)
            {
                try { await Task.Delay(wait, _endNow.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }

            if (_endNow.IsCancellationRequested)
                return _reason ?? WriteEndReasons.Disconnected;
            if (Remaining <= TimeSpan.Zero)
                return WriteEndReasons.TimeLimit;

            try
            {
                var timeout = (int)Math.Clamp(Remaining.TotalMilliseconds, 1, 1000);
                await _transport.RequestAsync(new byte[] { UdsServices.TesterPresent, 0x00 }, timeout, _endNow.Token).ConfigureAwait(false);
                missed = 0;
            }
            catch (Exception) when (!_endNow.IsCancellationRequested)
            {
                if (++missed >= MaxMissedAnswers)
                    return WriteEndReasons.NoContact;
            }
            catch (Exception)
            {
                return _reason ?? WriteEndReasons.Disconnected;
            }
        }
    }

    /// <summary>Sends the stop request until the ECU answers, a few times at most. Never throws.</summary>
    public static async Task<WriteRunEnd> StopAsync(
        IVehicleWriteTransport transport, byte[] stop, string reason, WriteSessionOptions options)
    {
        var end = new WriteRunEnd { Reason = reason };
        for (var attempt = 0; attempt < StopAttempts; attempt++)
        {
            try
            {
                var answer = await transport.RequestAsync(stop, options.StopTimeoutMs, CancellationToken.None).ConfigureAwait(false);
                if (answer.IsNegative)
                {
                    end = end with
                    {
                        Outcome = answer.Negative?.Nrc == UdsNrc.RequestCorrectlyReceivedResponsePending ? WriteOutcomes.NoAnswer : WriteOutcomes.Refused,
                        Negative = answer.Negative,
                    };
                    // "Busy, repeat request" ($21) asks for exactly that; any other refusal is final.
                    if (answer.Negative?.Nrc == 0x21)
                        continue;
                    return end;
                }

                if (WriteSession.IsPositiveAnswer(stop, answer.Data))
                {
                    return end with
                    {
                        Outcome = WriteOutcomes.Accepted, Negative = null, DataBase64 = Convert.ToBase64String(answer.Data),
                    };
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Host32] Stop request, attempt {attempt + 1}: {ex.Message}");
            }
        }

        return end;
    }
}
