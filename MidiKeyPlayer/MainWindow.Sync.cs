using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Avalonia.Threading;
using MidiKeyPlayer.Engine;
using MidiKeyPlayer.Midi;
using MidiKeyPlayer.Persist;

namespace MidiKeyPlayer;

public partial class MainWindow
{
    private EnsembleWindow? _ensembleWindow;

    internal EnsembleWindow? EnsembleWindowForDev => _ensembleWindow;

    private void Ensemble_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => OpenEnsembleWindow();

    internal EnsembleWindow OpenEnsembleForDev() => OpenEnsembleWindow();

    private EnsembleWindow OpenEnsembleWindow()
    {
        if (_ensembleWindow != null)
        {
            _ensembleWindow.Activate();
            return _ensembleWindow;
        }
        var win = new EnsembleWindow();
        win.AttachOwner(this);
        win.Closed += (_, _) => _ensembleWindow = null;
        _ensembleWindow = win;
        win.Show(this);
        InsertLog("已打开多人合奏窗口（在线房间 / 定时同奏）。");
        return win;
    }

    private List<int>? _syncVoiceMask;

    private List<int>? _syncRoomVoices;

    private int? _syncTranspose;

    internal List<int>? SyncVoiceMask => _syncVoiceMask;

    internal bool SyncMaskActive => _syncVoiceMask != null;

    internal void ApplySyncMaskForSettings(IReadOnlyList<int> voices, int transpose, IReadOnlyList<int>? roomVoices = null)
    {
        var mask = voices.ToList();
        var display = roomVoices != null && roomVoices.Count > 0
            ? roomVoices.Distinct().OrderBy(v => v).ToList()
            : null;
        bool changed = _syncVoiceMask == null
            || _syncTranspose != transpose
            || !_syncVoiceMask.SequenceEqual(mask)
            || (_syncRoomVoices == null) != (display == null)
            || (_syncRoomVoices != null && display != null && !_syncRoomVoices.SequenceEqual(display));
        _syncVoiceMask = mask;
        _syncRoomVoices = display;
        _syncTranspose = transpose;
        if (changed) RefreshVoiceRolesForSettings();
    }

    internal void ClearSyncMaskForSettings()
    {
        CancelSyncLeadIn();
        if (_syncVoiceMask == null && _syncRoomVoices == null && _syncTranspose == null) return;
        _syncVoiceMask = null;
        _syncRoomVoices = null;
        _syncTranspose = null;
        RefreshVoiceRolesForSettings();
    }

    internal int SyncVoiceCountForSettings() => _mixOrder.Count;

    internal string SyncVoiceNameForSettings(int index)
        => index >= 0 && index < _mixOrder.Count ? _mixOrder[index].Name : "";

    private void RefreshVoiceRolesForSettings()
    {
        UpdateVoiceRoles();
        RefreshPreview();
        UpdateTransportUi();
    }

    internal string SyncTrackPathForSettings => _parsed?.FilePath ?? "";

    internal string SyncTrackFingerprintForSettings()
    {
        string path = SyncTrackPathForSettings;
        if (path.Length == 0 || !File.Exists(path)) return "";
        try
        {
            using var stream = File.OpenRead(path);
            byte[] hash = SHA256.HashData(stream);
            return System.Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
        }
        catch (IOException)
        {
            return "";   
        }
        catch (UnauthorizedAccessException)
        {
            return "";
        }
    }

    internal (string Fingerprint, double DurationSec, List<string> VoiceNames)? SyncTrackInfoForSettings()
    {
        string fp = SyncTrackFingerprintForSettings();
        if (fp.Length == 0 || _parsed == null) return null;
        var names = new List<string>();
        foreach (var row in ActiveRows()) names.Add(row.Name);
        return (fp, _parsed.DurationSec, names);
    }

    internal void PrepareSyncTracksForSettings()
    {
        if (_tracks.Count == 0) return;
        bool already = _mixOrder.Count == _tracks.Count;
        if (already)
        {
            for (int i = 0; i < _tracks.Count; i++)
            {
                if (!ReferenceEquals(_mixOrder[i], _tracks[i])) { already = false; break; }
            }
        }
        if (already) return;

        foreach (var row in _tracks) row.IsMix = true;
        _mixOrder.Clear();
        foreach (var row in _tracks) _mixOrder.Add(row);
        SyncMixOrder();   
        InsertLog($"远程同演：已把 {_mixOrder.Count} 条声轨按列表顺序编号（声部 1 到 {_mixOrder.Count}），全场编号一致。");
    }

    internal double SyncProgressSecondsForSettings()
    {
        if (_engine is { IsRunning: true }) return _engine.ElapsedSeconds;
        return SliderProgress?.Value ?? 0;
    }

    internal bool SyncPlayingForSettings => _engine is { IsRunning: true };

    private DispatcherTimer? _syncLeadTimer;

    private void CancelSyncLeadIn()
    {
        _syncLeadTimer?.Stop();
        _syncLeadTimer = null;
    }

    internal void OpenMidiForEnsemble()
        => BtnOpen_Click(null, new Avalonia.Interactivity.RoutedEventArgs());

    internal void StartSyncPreviewForSettings(double positionSec, int leadInMs = 0)
    {
        CancelSyncLeadIn();
        if (leadInMs > 0)
        {
            double sec = leadInMs / 1000.0;
            InsertLog($"远程同演试听：{sec:F1} 秒后发声（不发按键，仅本机试听）。");
            LblStatus.Foreground = WarningBrush;
            LblStatus.Text = $"远程同演试听：{sec:F1} 秒后发声…";

            _syncLeadTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(1, leadInMs)) };
            _syncLeadTimer.Tick += (_, _) =>
            {
                CancelSyncLeadIn();
                StartSyncPreviewCore(positionSec);
            };
            _syncLeadTimer.Start();
            return;
        }
        StartSyncPreviewCore(positionSec);
    }

    private void StartSyncPreviewCore(double positionSec)
    {
        StopPreviewAudio();
        if (_engine is { IsRunning: true }) StopPlaybackNow();
        if (SliderProgress != null)
            SliderProgress.Value = System.Math.Clamp(positionSec, 0, System.Math.Max(0.1, SliderProgress.Maximum));
        _previewSeconds = System.Math.Max(0, positionSec);
        StartPreviewAudio();
    }

    internal void StartSyncPlaybackForSettings(double positionSec, int leadInMs = 0, Action<string>? onFail = null)
    {
        if (_engine is { IsRunning: true, IsPaused: true })
        {
            if (leadInMs > 0) WaitThenStartSync(positionSec, leadInMs, resume: true, onFail);
            else ResumeSyncPlaybackForSettings();
            return;
        }
        if (_engine is { IsRunning: true }) return;   

        if (leadInMs > 0) WaitThenStartSync(positionSec, leadInMs, resume: false, onFail);
        else StartSyncPlaybackCore(positionSec, onFail);
    }

    private void WaitThenStartSync(double positionSec, int leadInMs, bool resume, Action<string>? onFail = null)
    {
        CancelSyncLeadIn();
        double sec = leadInMs / 1000.0;
        string label = _schedulePlaybackStarted ? "定时同演" : "远程同演";
        InsertLog($"{label}：{sec:F1} 秒后开始（等全场落在同一拍上）。");
        LblStatus.Foreground = WarningBrush;
        LblStatus.Text = $"{label}：{sec:F1} 秒后开始…";

        _syncLeadTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(1, leadInMs)) };
        _syncLeadTimer.Tick += (_, _) =>
        {
            CancelSyncLeadIn();
            if (resume) ResumeSyncPlaybackForSettings();
            else StartSyncPlaybackCore(positionSec, onFail);
        };
        _syncLeadTimer.Start();
    }

    private void StartSyncPlaybackCore(double positionSec, Action<string>? onFail = null)
    {
        _scheduleFocusGuard = false;
        IntPtr fg = Input.InputSender.ForegroundWindow;
        if (fg != IntPtr.Zero && Input.InputSender.PidOfWindow(fg) == Environment.ProcessId)
        {
            string msg = "到点时前台仍是本程序，已取消发键（请先切到目标窗口；测试联机请点「试听测试」）。";
            InsertLog("远程同演：" + msg);
            LblStatus.Foreground = WarningBrush;
            LblStatus.Text = "前台仍是本程序，未发按键";
            onFail?.Invoke(msg);
            return;
        }
        if (SliderProgress != null)
        {
            SliderProgress.Value = System.Math.Clamp(positionSec, 0, System.Math.Max(0.1, SliderProgress.Maximum));
        }
        RequestPlay(skipCountdown: true, onFail);
    }

    internal void PauseSyncPlaybackForSettings()
    {
        CancelSyncLeadIn();
        if (_previewOn || (_previewSeq?.IsRunning ?? false))
            StopPreviewAudio();
        if (_engine is { IsRunning: true, IsPaused: false })
        {
            _engine.Pause();
            SetPauseUi(true);
        }
        else
        {
            UpdateTransportUi();
        }
    }

    internal void ResumeSyncPlaybackForSettings()
    {
        if (_engine is { IsRunning: true, IsPaused: true })
        {
            _engine.Resume();
            SetPauseUi(false);
        }
        else
        {
            UpdateTransportUi();
        }
    }

    internal void SeekSyncPlaybackForSettings(double positionSec)
    {
        if (_engine is { IsRunning: true })
        {
            double total = System.Math.Max(0.1, _engine.TotalSeconds);
            _engine.SeekFraction(System.Math.Clamp(positionSec / total, 0, 1));
            if (SliderProgress != null) SliderProgress.Value = System.Math.Clamp(positionSec, 0, total);
            return;
        }
        if (SliderProgress != null)
            SliderProgress.Value = System.Math.Clamp(positionSec, 0, System.Math.Max(0.1, SliderProgress.Maximum));
    }

    internal void SetSyncSpeedForSettings(double speed)
    {
        int percent = (int)System.Math.Clamp(speed * 100.0, 10, 400);
        if (SliderSpeed != null) SliderSpeed.Value = percent;   
    }

    internal void StopSyncPlaybackForSettings()
    {
        CancelSyncLeadIn();
        if (_previewOn || (_previewSeq?.IsRunning ?? false))
            StopPreviewAudio();
        StopPlaybackNow();
    }

    internal AppConfig SyncConfigForSettings => _cfg;

    internal string SyncKeymapNameForSettings => _keymap?.Name ?? KeymapProfile.Default.Name;

    internal Avalonia.Media.IBrush VoiceColorBrushForSettings(int voiceIndex)
        => voiceIndex >= 0
            ? ResourceBrush("BrushVoice" + Music.Mod(voiceIndex, PianoRoll.VoiceCount))
            : ResourceBrush("BrushTextMuted");

    internal bool ApplySyncKeymapForSettings(string keymapName)
    {
        if (string.IsNullOrWhiteSpace(keymapName)) return false;
        if (string.Equals(_keymap?.Name, keymapName, StringComparison.Ordinal)) return true;
        var loaded = KeymapProfile.LoadByName(keymapName);
        if (loaded == null) return false;
        KeymapProfile.Current = loaded;
        SyncKeymapUi();
        return true;
    }

    internal (int BestTranspose, int PlayableNotes, int TotalNotes) ComputeBestEnsembleTransposeForSettings(
        IReadOnlyList<(List<int> Voices, string KeymapName)> members)
    {
        if (_mixOrder.Count == 0) return (0, 0, 0);

        var evaluated = new List<(List<RawNote> Notes, KeymapProfile Profile)>();
        foreach (var (voices, keymapName) in members)
        {
            var raw = new List<RawNote>();
            foreach (int v in voices)
            {
                if (v < 0 || v >= _mixOrder.Count) continue;
                var cand = _mixOrder[v].Candidate;
                foreach (var n in cand.Notes)
                {
                    raw.Add(new RawNote
                    {
                        Pitch = n.Pitch,
                        Start = n.Start,
                        End = n.End,
                        Velocity = n.Velocity,
                        Channel = n.Channel,
                        Voice = v,
                    });
                }
            }
            if (raw.Count == 0) continue;
            var prof = KeymapProfile.LoadByName(keymapName) ?? _keymap ?? KeymapProfile.Default;
            evaluated.Add((raw, prof));
        }

        if (evaluated.Count == 0) return (0, 0, 0);

        var savedCurrent = KeymapProfile.Current;
        int lo = -AppConfig.MaxTransposeSemitones;
        int hi = AppConfig.MaxTransposeSemitones;
        int bestT = 0;
        int bestPlayable = -1;
        int bestSkip = int.MaxValue;
        int totalNotes = 0;
        foreach (var e in evaluated) totalNotes += e.Notes.Count;

        try
        {
            for (int t = lo; t <= hi; t++)
            {
                int playable = 0;
                int skip = 0;
                foreach (var (raw, prof) in evaluated)
                {
                    KeymapProfile.Current = prof;
                    var mapped = NoteMapper.Map(raw, t, manualBaseOctave: null, foldOctave: _cfg.FoldOctave);
                    int p = NoteMapper.Playable(mapped.Notes).Count;
                    playable += p;
                    skip += mapped.SkipCount;
                }

                bool win = playable > bestPlayable
                           || (playable == bestPlayable && skip < bestSkip)
                           || (playable == bestPlayable && skip == bestSkip && Math.Abs(t) < Math.Abs(bestT));
                if (win)
                {
                    bestPlayable = playable;
                    bestSkip = skip;
                    bestT = t;
                }
            }
        }
        finally
        {
            KeymapProfile.Current = savedCurrent;
        }

        return (bestT, Math.Max(0, bestPlayable), totalNotes);
    }

    internal void InsertSyncLogForSettings(string message) => InsertLog(message);

    internal void SaveConfigForSettings() => _cfg.Save();

    internal Task<bool> CopyTextForSettingsAsync(Avalonia.Controls.Window owner, string text)
        => CopyTextToClipboard(owner, text);
}
