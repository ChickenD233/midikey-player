using System.Diagnostics;

namespace MidiKeyPlayer.Engine;

internal enum SyncScheduleState
{
    Idle = 0,
    Calibrating = 1,
    Armed = 2,
    Due = 3,
    Cancelled = 4,
    Failed = 5,
}

/// <summary>
/// 一次定时同演的等待器。
/// 先用 SNTP 校准本地时钟（失败就用本机时钟），再按单调时钟等到开始时刻。
/// 开始前 LeadMs 毫秒发 Due，让主窗去倒数并开播。
/// </summary>
internal sealed class SyncScheduleSession : IDisposable
{
    internal const int LeadMs = 6000;
    internal const int RecalibrateBeforeMs = 30_000;

    private readonly SyncPlan _plan;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();

    private long _targetTicks;
    private double _offsetMs;
    private double _rttMs;
    private string _timeServer = "";
    private bool _calibrated;
    private bool _started;
    private bool _disposed;
    private SyncScheduleState _state = SyncScheduleState.Idle;
    private string _error = "";

    internal event Action? Due;
    internal event Action<string>? Log;

    internal SyncScheduleSession(SyncPlan plan)
    {
        _plan = plan;
        double remainingMs = plan.AtUnixMs - UnixMsNowDouble();
        _targetTicks = Stopwatch.GetTimestamp() + MsToTicks(remainingMs);
    }

    internal SyncPlan Plan => _plan;

    internal SyncScheduleState State
    {
        get { lock (_gate) return _state; }
    }

    internal bool Calibrated
    {
        get { lock (_gate) return _calibrated; }
    }

    internal double OffsetMs
    {
        get { lock (_gate) return _offsetMs; }
    }

    internal double RttMs
    {
        get { lock (_gate) return _rttMs; }
    }

    internal string TimeServer
    {
        get { lock (_gate) return _timeServer; }
    }

    internal string Error
    {
        get { lock (_gate) return _error; }
    }

    /// <summary>距离开始还剩多少毫秒。本机单调时钟，不受系统时间跳变影响。</summary>
    internal double RemainingMs
    {
        get
        {
            lock (_gate)
            {
                return (_targetTicks - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;
            }
        }
    }

    internal void Start()
    {
        lock (_gate)
        {
            if (_disposed || _started) return;
            _started = true;
            _state = SyncScheduleState.Calibrating;
        }
        _ = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        try
        {
            TimeCalibration? first = await NetworkTime.CalibrateAsync(_cts.Token).ConfigureAwait(false);
            ApplyCalibration(first, firstTime: true);
            if (Calibrated && RemainingMs < -2000)
            {
                SetFailed("开始时间已经过去。请让房主重新生成同演串。");
                return;
            }

            bool recalibrated = false;
            while (!_cts.IsCancellationRequested)
            {
                double remain = RemainingMs;
                if (remain <= 0) break;
                if (remain <= LeadMs)
                {
                    Fire();
                    return;
                }

                if (!recalibrated && remain <= RecalibrateBeforeMs)
                {
                    recalibrated = true;
                    TimeCalibration? again = await NetworkTime.CalibrateAsync(_cts.Token).ConfigureAwait(false);
                    ApplyCalibration(again, firstTime: false);
                    continue;
                }

                double waitMs = remain - LeadMs;
                if (!recalibrated) waitMs = Math.Min(waitMs, remain - RecalibrateBeforeMs);
                waitMs = Math.Clamp(waitMs, 10, 60_000);
                await Task.Delay(TimeSpan.FromMilliseconds(waitMs), _cts.Token).ConfigureAwait(false);
            }

            if (!_cts.IsCancellationRequested) Fire();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SetFailed("定时同演出错：" + ex.Message);
        }
    }

    private void ApplyCalibration(TimeCalibration? calibration, bool firstTime)
    {
        string? message = null;
        lock (_gate)
        {
            if (_disposed || _state is SyncScheduleState.Cancelled or SyncScheduleState.Failed)
                return;
            if (calibration == null)
            {
                if (firstTime)
                {
                    _state = SyncScheduleState.Armed;
                    message = "校时失败，改用本机时钟。请检查网络，或把电脑时间调准。";
                }
                else
                {
                    message = _calibrated
                        ? "再次校时失败，沿用上次的校时结果。"
                        : "再次校时失败，继续使用本机时钟。";
                }
            }
            else
            {
                TimeCalibration c = calibration.Value;
                _offsetMs = c.OffsetMs;
                _rttMs = c.RttMs;
                _timeServer = c.Server;
                _calibrated = true;
                double remainMs = _plan.AtUnixMs - (UnixMsNowDouble() + _offsetMs);
                _targetTicks = Stopwatch.GetTimestamp() + MsToTicks(remainMs);
                if (firstTime) _state = SyncScheduleState.Armed;
                string sign = c.OffsetMs >= 0 ? "+" : "";
                message = $"校时成功：{c.Server}；时钟偏差 {sign}{c.OffsetMs:0.0} 毫秒，往返 {c.RttMs:0} 毫秒。";
            }
        }
        if (message != null) RaiseLog(message);
    }

    private void Fire()
    {
        bool raise = false;
        lock (_gate)
        {
            if (_disposed || !_started) return;
            if (_state is SyncScheduleState.Cancelled or SyncScheduleState.Failed or SyncScheduleState.Due) return;
            _state = SyncScheduleState.Due;
            raise = true;
        }
        if (raise) RaiseDue();
    }

    private void SetFailed(string error)
    {
        lock (_gate)
        {
            if (_disposed || _state is SyncScheduleState.Due or SyncScheduleState.Cancelled) return;
            _state = SyncScheduleState.Failed;
            _error = error;
        }
        RaiseLog(error);
    }

    internal void Cancel()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_state is SyncScheduleState.Due or SyncScheduleState.Cancelled) return;
            _state = SyncScheduleState.Cancelled;
        }
        try { _cts.Cancel(); } catch { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            if (_state != SyncScheduleState.Due) _state = SyncScheduleState.Cancelled;
        }
        try { _cts.Cancel(); } catch { }
    }

    private void RaiseLog(string message)
    {
        try { Log?.Invoke(message); } catch { }
    }

    private void RaiseDue()
    {
        try { Due?.Invoke(); } catch { }
    }

    private static double UnixMsNowDouble()
        => (DateTimeOffset.UtcNow.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / (double)TimeSpan.TicksPerMillisecond;

    private static long MsToTicks(double ms)
        => (long)Math.Round(ms * Stopwatch.Frequency / 1000.0);
}
