using System.Collections.Generic;
using System.Linq;
using Avalonia.Threading;
using MidiKeyPlayer.Engine;

namespace MidiKeyPlayer;

public partial class MainWindow
{
    private SyncScheduleSession? _schedule;
    private bool _schedulePlaybackStarted;
    private bool _scheduleFocusGuard;
    private bool _scheduledRawTimeline;

    internal SyncScheduleSession? ScheduledSyncForSettings => _schedule;

    internal bool ScheduledSyncPlayingForSettings
        => _schedulePlaybackStarted && _engine is { IsRunning: true };

    internal bool ScheduledSyncPendingForSettings => _schedule != null;

    internal double LocalSpeedForSettings => System.Math.Clamp((SliderSpeed?.Value ?? 100) / 100.0,
        PlaybackEngine.MinSpeed, PlaybackEngine.MaxSpeed);

    internal int LocalTransposeForSettings => (int)System.Math.Round(SliderTranspose?.Value ?? 0);

    internal int SyncTransposeForSettings => _syncTranspose ?? LocalTransposeForSettings;

    internal int SyncVoiceMaskCountForSettings => _syncVoiceMask?.Count ?? 0;

    /// <summary>
    /// 定时同演的开始点。房主当前进度可能扣过开头空拍，这里换算回原曲时间。
    /// 所有人统一按原曲时间开始，才不会因为各自声部的首音不同而错拍。
    /// </summary>
    internal double SyncRawProgressSecondsForSettings()
    {
        _ = ComputeAutoNotes();   // 刷新 _removedLeadSec
        double pos = SyncProgressSecondsForSettings();
        if (_scheduledRawTimeline) return pos;
        return pos + (ChkTrimLead.IsChecked == true ? _removedLeadSec : 0);
    }

    internal bool TryArmScheduledSyncForSettings(SyncPlan plan, out string error)
    {
        error = "";
        if (_schedule != null)
        {
            if (_schedulePlaybackStarted && _engine is { IsRunning: true })
            {
                error = "上一场定时同演还在播放。先点「停止」，再设下一场。";
                return false;
            }
            FinishScheduledPlayback();
        }

        var info = SyncTrackInfoForSettings();
        if (info == null)
        {
            error = "主界面还没载入 MIDI。先导入同一首曲子，再待命。";
            return false;
        }
        if (!string.Equals(info.Value.Fingerprint, plan.Fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            error = $"两边不是同一份文件：本机指纹 {info.Value.Fingerprint}，同演串指纹 {plan.Fingerprint}。";
            return false;
        }
        if (info.Value.DurationSec > 0 && plan.PositionSec > info.Value.DurationSec + 0.5)
        {
            error = "同演串的起点超过了这首曲子的长度。请让房主重新生成同演串。";
            return false;
        }

        PrepareSyncTracksForSettings();
        int voiceCount = SyncVoiceCountForSettings();
        if (plan.VoiceCount > 0 && plan.VoiceCount != voiceCount)
        {
            error = $"声部数对不上：同演串是 {plan.VoiceCount} 个，本机是 {voiceCount} 个。请用同一份文件与同一版程序。";
            return false;
        }

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (plan.AtUnixMs <= now + 1000)
        {
            error = "这个开始时间已经过去或太近。请让房主重新生成同演串。";
            return false;
        }

        var session = new SyncScheduleSession(plan);
        session.Log += OnScheduleLog;
        session.Due += OnScheduleDue;
        _schedule = session;
        _schedulePlaybackStarted = false;
        _scheduleFocusGuard = false;
        _syncVoiceMask = new List<int>();
        _syncTranspose = System.Math.Clamp(plan.Transpose, -24, 24);
        RefreshVoiceRolesForSettings();
        session.Start();

        InsertLog($"定时同演：已待命，{plan.AtLocal:yyyy-MM-dd HH:mm:ss}（本地时间）开始；" +
                  $"起点 {plan.PositionSec:F1} 秒，速度 {plan.Speed * 100:F0}%。");
        return true;
    }

    internal void SetScheduledSyncVoicesForSettings(IReadOnlyList<int> voices, int transpose)
    {
        if (_schedule == null || _schedulePlaybackStarted) return;
        ApplySyncMaskForSettings(voices, transpose);
    }

    internal void CancelScheduledSyncForSettings()
    {
        if (_schedule == null) return;
        if (_schedulePlaybackStarted && _engine is { IsRunning: true })
        {
            InsertLog("定时同演：已经在播放。要停就按主界面的停止。");
            return;
        }
        FinishScheduledPlayback();
    }

    private void OnScheduleLog(string message)
        => Dispatcher.UIThread.Post(() => InsertLog("定时同演：" + message));

    private void OnScheduleDue()
    {
        Dispatcher.UIThread.Post(() =>
        {
            var session = _schedule;
            if (session == null || session.State != SyncScheduleState.Due) return;

            if (_syncVoiceMask == null || _syncVoiceMask.Count == 0)
            {
                FinishScheduledPlayback();
                InsertLog("定时同演：本机没有勾选声部，已取消本次开始。");
                return;
            }

            if (_engine is { IsRunning: true } || _busy) StopPlaybackNow();

            // 声部掩码按“所有声轨、文件顺序”编号。待命期间用户改过合奏勾选时，这里恢复同一顺序。
            PrepareSyncTracksForSettings();
            SetSyncSpeedForSettings(session.Plan.Speed);
            _scheduledRawTimeline = true;
            RefreshPreview();

            double remain = System.Math.Clamp(session.RemainingMs, 0, 15_000);
            _schedulePlaybackStarted = true;
            _scheduleFocusGuard = true;
            InsertLog($"定时同演：到点，自动开始（还剩 {remain / 1000.0:F1} 秒）。");
            StartSyncPlaybackForSettings(session.Plan.PositionSec, (int)System.Math.Round(remain),
                reason => OnScheduledStartFailed(session, reason));
        });
    }

    private void OnScheduledStartFailed(SyncScheduleSession session, string reason)
    {
        if (!ReferenceEquals(_schedule, session)) return;
        FinishScheduledPlayback();
        InsertLog("定时同演：" + reason);
    }

    /// <summary>本轮的定时同演结束（自然放完、手动停止、开始失败、取消）。</summary>
    private void FinishScheduledPlayback()
    {
        CancelSyncLeadIn();
        bool wasStarted = _schedulePlaybackStarted;
        var session = _schedule;
        _schedule = null;
        _schedulePlaybackStarted = false;
        _scheduleFocusGuard = false;
        if (session != null)
        {
            session.Log -= OnScheduleLog;
            session.Due -= OnScheduleDue;
            session.Dispose();
        }
        _scheduledRawTimeline = false;
        ClearSyncMaskForSettings();
        if (wasStarted) InsertLog("定时同演：本轮结束。");
    }

    private void CancelScheduleIfTrackDiffers()
    {
        var session = _schedule;
        if (session == null || _schedulePlaybackStarted) return;
        string fp = SyncTrackFingerprintForSettings();
        if (string.Equals(fp, session.Plan.Fingerprint, StringComparison.OrdinalIgnoreCase)) return;
        FinishScheduledPlayback();
        InsertLog("定时同演：换成了别的曲目，已取消待命。");
    }
}
