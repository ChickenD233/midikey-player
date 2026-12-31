using System.Collections.ObjectModel;
using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MidiKeyPlayer.Engine;

namespace MidiKeyPlayer;

public partial class EnsembleWindow : Window
{
    private MainWindow? _mainWindow;
    private SyncSession? _sync;

    private readonly ObservableCollection<SyncPeerRow> _syncPeerRows = new();
    private readonly ObservableCollection<SyncVoiceRow> _syncVoiceRows = new();

    private DispatcherTimer? _syncUiTimer;
    private string _syncFingerprint = "";
    private bool _syncUiUpdating;

    public EnsembleWindow()
    {
        InitializeComponent();
        Closing += (_, _) =>
        {
            StopSyncUiTimer();
            CloseSyncSession();
        };
    }

    internal void AttachOwner(MainWindow owner)
    {
        _mainWindow = owner;
        InitSyncPage();
        InitScheduleUi();
    }

    private void InitSyncPage()
    {
        if (SyncPeerList != null) SyncPeerList.ItemsSource = _syncPeerRows;
        if (SyncVoiceList != null) SyncVoiceList.ItemsSource = _syncVoiceRows;

        var cfg = _mainWindow?.SyncConfigForSettings;
        if (cfg != null)
        {
            if (TxtSyncName != null && cfg.SyncPeerName.Length > 0) TxtSyncName.Text = cfg.SyncPeerName;
            string savedHost = SyncRoomInfo.NormalizeHost(cfg.SyncBroker);
            if (savedHost.EndsWith(".workers.dev", StringComparison.OrdinalIgnoreCase))
            {
                savedHost = SyncRoomInfo.DefaultRelayHost;
                cfg.SyncBroker = savedHost;
            }
            if (TxtSyncBroker != null && savedHost.Length > 0) TxtSyncBroker.Text = savedHost;
            if (TxtSyncRoom != null && cfg.SyncRoomName.Length > 0) TxtSyncRoom.Text = cfg.SyncRoomName;
            if (CmbSyncCountdown != null)
                CmbSyncCountdown.SelectedIndex = Math.Clamp(cfg.SyncCountdownIndex, 0, 4);
        }
        if (CmbSyncCountdown != null && CmbSyncCountdown.SelectedIndex < 0) CmbSyncCountdown.SelectedIndex = 1;
        UpdateRelayPillText();
        RefreshSyncUi();
    }

    private void UpdateRelayPillText()
    {
        if (TxtRelayPill == null) return;
        string host = SyncRoomInfo.NormalizeHost(TxtSyncBroker?.Text);
        if (host.Length == 0) host = SyncRoomInfo.DefaultRelayHost;
        TxtRelayPill.Text = $"服务器：{host}";
    }

    private void ModeOnline_Click(object? sender, RoutedEventArgs e) => SetMode(online: true);

    private void ModeSchedule_Click(object? sender, RoutedEventArgs e) => SetMode(online: false);

    private void SetMode(bool online)
    {
        if (OnlineModePanel != null) OnlineModePanel.IsVisible = online;
        if (ScheduleModePanel != null) ScheduleModePanel.IsVisible = !online;

        if (BtnModeOnline != null)
        {
            BtnModeOnline.Classes.Set("segActive", online);
            BtnModeOnline.Classes.Set("segIdle", !online);
        }
        if (BtnModeSchedule != null)
        {
            BtnModeSchedule.Classes.Set("segActive", !online);
            BtnModeSchedule.Classes.Set("segIdle", online);
        }
        RefreshSyncUi();
    }

    private void ToggleRelayAdv_Click(object? sender, RoutedEventArgs e)
    {
        if (RelayAdvPanel == null) return;
        RelayAdvPanel.IsVisible = !RelayAdvPanel.IsVisible;
    }

    private void ResetRelayHost_Click(object? sender, RoutedEventArgs e)
    {
        if (TxtSyncBroker != null) TxtSyncBroker.Text = SyncRoomInfo.DefaultRelayHost;
        UpdateRelayPillText();
    }

    private void CloseSyncSession()
    {
        bool hadRoom = _sync != null;
        if (_sync != null)
        {
            _sync.Dispose();
            _sync = null;
        }
        if (hadRoom) _mainWindow?.ClearSyncMaskForSettings();
    }

    internal void OnMainTrackChanged()
        => Dispatcher.UIThread.Post(() =>
        {
            SyncTrackFromMainWindow();
            RefreshSyncUi();
        });

    private void SyncTrackFromMainWindow()
    {
        string fp = _mainWindow?.SyncTrackFingerprintForSettings() ?? "";
        bool changed = fp != _syncFingerprint;
        _syncFingerprint = fp;
        if (fp.Length > 0 && _sync != null)
        {
            int curCount = _mainWindow?.SyncVoiceCountForSettings() ?? 0;
            if (changed || curCount == 0)
                _mainWindow?.PrepareSyncTracksForSettings();

            if (_sync.SelfVoice.Length == 0 && (_mainWindow?.SyncVoiceCountForSettings() ?? 0) > 0)
            {
                _sync.SetSelfVoice("1");
                PushMaskToMainWindow();
            }
        }
    }

    private void RefreshSyncUi()
    {
        UpdateRelayPillText();
        SyncTrackFromMainWindow();

        bool inRoom = _sync != null && _sync.Connection != SyncConnState.Offline;
        if (SyncLobbyPanel != null) SyncLobbyPanel.IsVisible = !inRoom;
        if (SyncRoomPanel != null) SyncRoomPanel.IsVisible = inRoom;

        if (!inRoom)
        {
            RefreshScheduleUi();
            return;
        }

        var session = _sync!;
        bool isHost = session.IsHost;
        var peers = session.SnapshotPeers();
        int ready = 0;
        foreach (var p in peers) if (p.Ready) ready++;

        if (TxtSyncRoomBadge != null) TxtSyncRoomBadge.Text = $"房间：{session.Room.RoomName}";
        if (TxtSyncConnPill != null)
        {
            TxtSyncConnPill.Text = session.Connection switch
            {
                SyncConnState.Connecting => "连接中…",
                SyncConnState.Reconnecting => "重连中…",
                SyncConnState.Online => $"{peers.Count} 人在线",
                _ => "未连接",
            };
        }

        if (BtnSyncCopyInvite != null) BtnSyncCopyInvite.IsVisible = isHost;
        if (RowSyncCountdown != null) RowSyncCountdown.IsVisible = isHost;
        if (TxtSyncMemberHeader != null) TxtSyncMemberHeader.Text = $"房间成员 ({peers.Count})";
        if (TxtSyncReadyCount != null) TxtSyncReadyCount.Text = $"{ready}/{peers.Count} 已准备";

        if (TxtSyncTrack != null)
        {
            string path = _mainWindow?.SyncTrackPathForSettings ?? "";
            string fileName = path.Length > 0 ? Path.GetFileName(path) : "";
            TxtSyncTrack.Text = _syncFingerprint.Length == 0
                ? "还没选曲子，点右上角「选择 MIDI…」"
                : fileName;
        }

        ApplySyncTransportUi(BuildSyncUiState(session, isHost));

        if (ChkSyncReady != null && ChkSyncReady.IsChecked != (session.SelfPeer()?.Ready ?? false))
        {
            _syncUiUpdating = true;
            ChkSyncReady.IsChecked = session.SelfPeer()?.Ready ?? false;
            _syncUiUpdating = false;
        }

        RebuildSyncPeerRows();
        RebuildSyncVoiceRows();
    }

    private void RebuildSyncPeerRows()
    {
        if (_sync == null) return;
        var peers = _sync.SnapshotPeers();
        string selfId = _sync.PeerId;
        _syncPeerRows.Clear();
        foreach (var p in peers)
        {
            string rawName = string.IsNullOrWhiteSpace(p.Name) ? "无名" : p.Name;
            string initial = rawName.Substring(0, 1);
            _syncPeerRows.Add(new SyncPeerRow
            {
                Mark = p.Id == selfId ? "●" : "",
                Initial = initial,
                Name = rawName + (p.Id == selfId ? "（我）" : ""),
                Voices = p.Voice.Length > 0 ? $"声部 {p.Voice}" : "未选声部",
                Transpose = "",
                ReadyText = p.Ready ? "已准备" : "未准备",
            });
        }
    }

    private void RebuildSyncVoiceRows()
    {
        if (_sync == null) return;
        int voiceCount = _mainWindow?.SyncVoiceCountForSettings() ?? 0;
        var mine = new HashSet<int>(ParseVoices(_sync.SelfVoice));

        _syncVoiceRows.Clear();
        for (int v = 0; v < voiceCount; v++)
        {
            string name = _mainWindow?.SyncVoiceNameForSettings(v) ?? $"声部 {v + 1}";
            _syncVoiceRows.Add(new SyncVoiceRow
            {
                Index = v,
                Label = $"{v + 1}. {name}",
                IsMine = mine.Contains(v),
                Tip = "勾上即由你弹奏这个声部",
            });
        }
    }

    internal static List<int> ParseVoices(string text)
    {
        var list = new List<int>();
        if (string.IsNullOrWhiteSpace(text)) return list;
        foreach (string part in text.Split('、', StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(part.Trim(), out int n) && n >= 1) list.Add(n - 1);
        }
        return list;
    }

    internal static string FormatVoices(IEnumerable<int> voices)
    {
        var list = new List<int>(voices);
        if (list.Count == 0) return "";
        list.Sort();
        return string.Join("、", list.ConvertAll(v => (v + 1).ToString()));
    }

    private void SyncHost_Click(object? sender, RoutedEventArgs e)
    {
        var cfg = _mainWindow?.SyncConfigForSettings;
        string roomName = (TxtSyncRoom?.Text ?? "").Trim();
        string password = TxtSyncPass?.Text ?? "";
        string host = SyncRoomInfo.NormalizeHost(TxtSyncBroker?.Text);
        if (host.Length == 0) host = SyncRoomInfo.DefaultRelayHost;

        if (!SyncRoomInfo.IsValidRoomName(roomName))
        {
            SaySync("请输入房间名（1 到 32 个字）。");
            return;
        }
        if (!SyncRoomInfo.IsValidPassword(password))
        {
            SaySync("密码太长了（最多 128 个字符）。");
            return;
        }

        var room = new SyncRoomInfo { Host = host, RoomName = roomName, Password = password };
        if (cfg != null)
        {
            cfg.SyncRoomName = roomName;
            cfg.SyncBroker = host;
        }
        StartSyncSession(room, isHost: true);
    }

    private void SyncJoin_Click(object? sender, RoutedEventArgs e)
    {
        string text = TxtSyncInvite?.Text ?? "";
        if (!SyncRoomInfo.TryParse(text, out var room, out string error) || room == null)
        {
            SaySync(error);
            return;
        }
        StartSyncSession(room, isHost: false);
    }

    private void StartSyncSession(SyncRoomInfo room, bool isHost)
    {
        if (_mainWindow?.ScheduledSyncPlayingForSettings == true)
        {
            SaySync("定时同奏正在播放，请先停止再进房间。");
            return;
        }
        _mainWindow?.CancelScheduledSyncForSettings();
        CloseSyncSession();
        SaySync("");

        var cfg = _mainWindow?.SyncConfigForSettings;
        string name = (TxtSyncName?.Text ?? "").Trim();
        if (name.Length == 0) name = Environment.UserName;

        string peerId = cfg?.SyncPeerId ?? "";
        if (peerId.Length == 0)
        {
            peerId = SyncRoomInfo.NewPeerId();
            if (cfg != null) cfg.SyncPeerId = peerId;
        }
        if (cfg != null)
        {
            cfg.SyncPeerName = name;
            cfg.SyncBroker = room.Host;
            cfg.SyncRoomName = room.RoomName;
            cfg.SyncIntroSeen = true;
            _mainWindow?.SaveConfigForSettings();
        }

        var session = new SyncSession(room, peerId, name, isHost);
        if (CmbSyncCountdown != null) session.CountdownSec = CountdownFromIndex(CmbSyncCountdown.SelectedIndex);
        _sync = session;

        session.ConnectionChanged += OnSyncConnectionChanged;
        session.RoomChanged += OnSyncRoomChanged;
        session.StartRequested += OnSyncStartRequested;
        session.PreviewRequested += OnSyncPreviewRequested;
        session.PauseRequested += OnSyncPauseRequested;
        session.ResumeRequested += OnSyncResumeRequested;
        session.SeekRequested += OnSyncSeekRequested;
        session.SpeedRequested += OnSyncSpeedRequested;
        session.StopRequested += OnSyncStopRequested;
        session.Log += OnSyncLog;
        session.Faulted += OnSyncFaulted;

        _mainWindow?.PrepareSyncTracksForSettings();
        _syncFingerprint = _mainWindow?.SyncTrackFingerprintForSettings() ?? "";

        string initialVoice = (_mainWindow?.SyncVoiceCountForSettings() ?? 0) > 0 ? "1" : "";
        session.Connect(initialVoice);
        if (initialVoice.Length > 0) PushMaskToMainWindow();

        StartSyncUiTimer();
        RefreshSyncUi();
    }

    private void SyncLeave_Click(object? sender, RoutedEventArgs e)
    {
        CloseSyncSession();
        RefreshSyncUi();
    }

    private static int CountdownFromIndex(int index)
        => index switch { 0 => 2, 1 => 3, 2 => 5, 3 => 10, 4 => 15, _ => 3 };

    private void SyncCountdown_Changed(object? sender, SelectionChangedEventArgs e)
    {
        int sec = CountdownFromIndex(CmbSyncCountdown?.SelectedIndex ?? 1);
        if (_sync != null) _sync.CountdownSec = sec;
        var cfg = _mainWindow?.SyncConfigForSettings;
        if (cfg != null)
        {
            cfg.SyncCountdownIndex = Math.Clamp(CmbSyncCountdown?.SelectedIndex ?? 1, 0, 4);
            _mainWindow?.SaveConfigForSettings();
        }
        RefreshSyncUi();
    }

    private async void SyncCopyInvite_Click(object? sender, RoutedEventArgs e)
    {
        if (_sync == null) return;
        bool ok = _mainWindow != null && await _mainWindow.CopyTextForSettingsAsync(this, _sync.InviteText);
        if (TxtSyncCopied != null) TxtSyncCopied.Text = ok ? "已复制" : "复制失败";
    }

    private void OnSyncConnectionChanged(SyncConnState state)
        => Dispatcher.UIThread.Post(() => { RefreshSyncUi(); PushMaskToMainWindow(); });

    private void OnSyncRoomChanged()
        => Dispatcher.UIThread.Post(() => { RefreshSyncUi(); PushMaskToMainWindow(); });

    private void OnSyncLog(string message)
        => Dispatcher.UIThread.Post(() => _mainWindow?.InsertSyncLogForSettings(message));

    private void OnSyncFaulted(string message)
        => Dispatcher.UIThread.Post(() =>
        {
            _mainWindow?.InsertSyncLogForSettings(message);
            SaySync(message);
            if (TxtSyncHint != null) TxtSyncHint.Text = message;
            RefreshSyncUi();
        });

    private void OnSyncStartRequested(double positionSec)
        => Dispatcher.UIThread.Post(() =>
        {
            _mainWindow?.StartSyncPlaybackForSettings(positionSec, _sync?.LeadInMs ?? 0);
            RefreshSyncUi();
        });

    private void OnSyncPreviewRequested(double positionSec)
        => Dispatcher.UIThread.Post(() =>
        {
            _mainWindow?.StartSyncPreviewForSettings(positionSec, _sync?.LeadInMs ?? 0);
            RefreshSyncUi();
        });

    private void OnSyncPauseRequested()
        => Dispatcher.UIThread.Post(() => { _mainWindow?.PauseSyncPlaybackForSettings(); RefreshSyncUi(); });

    private void OnSyncResumeRequested()
        => Dispatcher.UIThread.Post(() => { _mainWindow?.ResumeSyncPlaybackForSettings(); RefreshSyncUi(); });

    private void OnSyncSeekRequested(double positionSec)
        => Dispatcher.UIThread.Post(() => { _mainWindow?.SeekSyncPlaybackForSettings(positionSec); RefreshSyncUi(); });

    private void OnSyncSpeedRequested(double speed)
        => Dispatcher.UIThread.Post(() => { _mainWindow?.SetSyncSpeedForSettings(speed); RefreshSyncUi(); });

    private void OnSyncStopRequested()
        => Dispatcher.UIThread.Post(() => { _mainWindow?.StopSyncPlaybackForSettings(); RefreshSyncUi(); });

    private void SyncOpenMidi_Click(object? sender, RoutedEventArgs e)
        => _mainWindow?.OpenMidiForEnsemble();

    private List<int> CurrentVoiceSelection()
    {
        var list = new List<int>();
        foreach (var row in _syncVoiceRows) if (row.IsMine) list.Add(row.Index);
        return list;
    }

    private void SyncVoiceToggle_Click(object? sender, RoutedEventArgs e)
    {
        if (_sync == null) return;
        string voices = FormatVoices(CurrentVoiceSelection());
        _sync.SetSelfVoice(voices);
        PushMaskToMainWindow();
        RefreshSyncUi();
    }

    private void SyncReady_Click(object? sender, RoutedEventArgs e)
    {
        if (_sync == null || _syncUiUpdating) return;
        _sync.SetSelfReady(ChkSyncReady?.IsChecked == true);
        RefreshSyncUi();
    }

    private void SyncPreview_Click(object? sender, RoutedEventArgs e)
    {
        if (_sync is not { IsHost: true } session) return;
        SyncTrackFromMainWindow();
        if (_syncFingerprint.Length == 0)
        {
            if (TxtSyncHint != null) TxtSyncHint.Text = "请先点右上角「选择 MIDI…」选一首曲子。";
            return;
        }
        if (_sync.SelfVoice.Length == 0 && (_mainWindow?.SyncVoiceCountForSettings() ?? 0) > 0)
        {
            _sync.SetSelfVoice("1");
            PushMaskToMainWindow();
        }
        session.HostStart(_mainWindow?.SyncProgressSecondsForSettings() ?? 0, preview: true);
        RefreshSyncUi();
    }

    private void SyncPrimary_Click(object? sender, RoutedEventArgs e)
    {
        if (_sync is not { IsHost: true } session) return;
        switch (session.Transport)
        {
            case SyncTransport.Playing:
                session.HostPause();
                break;
            case SyncTransport.Paused:
                session.HostResume(_mainWindow?.SyncProgressSecondsForSettings() ?? 0);
                break;
            default:
                SyncTrackFromMainWindow();
                if (_syncFingerprint.Length == 0)
                {
                    if (TxtSyncHint != null) TxtSyncHint.Text = "请先点右上角「选择 MIDI…」选一首曲子。";
                    return;
                }
                session.HostStart(_mainWindow?.SyncProgressSecondsForSettings() ?? 0);
                break;
        }
        RefreshSyncUi();
    }

    private void SyncStop_Click(object? sender, RoutedEventArgs e)
    {
        _sync?.HostStop();
        RefreshSyncUi();
    }

    private sealed class SyncUiState
    {
        public bool IsHost;
        public SyncTransport Transport = SyncTransport.Idle;
        public bool HasTrack;
        public int Peers;
        public int Ready;
        public string NotReadyNames = "";
        public bool LeadIn;
        public int CountdownSec = 3;
    }

    private SyncUiState BuildSyncUiState(SyncSession session, bool isHost)
    {
        var peers = session.SnapshotPeers();
        int ready = 0;
        var notReady = new List<string>();
        foreach (var p in peers)
        {
            if (p.Ready) ready++;
            else notReady.Add(p.Name.Length > 0 ? p.Name : "未命名");
        }
        return new SyncUiState
        {
            IsHost = isHost,
            Transport = session.Transport,
            HasTrack = _syncFingerprint.Length > 0,
            Peers = peers.Count,
            Ready = ready,
            NotReadyNames = string.Join("、", notReady),
            LeadIn = session.Transport == SyncTransport.Playing && session.LeadInMs > 0,
            CountdownSec = session.CountdownSec,
        };
    }

    private void ApplySyncTransportUi(SyncUiState s)
    {
        if (BtnSyncPrimary != null)
        {
            BtnSyncPrimary.IsVisible = s.IsHost;
            BtnSyncPrimary.Content = s.Transport switch
            {
                SyncTransport.Playing => "⏸ 暂停",
                SyncTransport.Paused => "▶ 继续",
                SyncTransport.Stopped => "▶ 重新开始",
                _ => $"▶ 开始合奏 ({s.CountdownSec}s)",
            };
            BtnSyncPrimary.IsEnabled = s.IsHost && s.Transport switch
            {
                SyncTransport.Playing => true,
                SyncTransport.Paused => true,
                _ => s.HasTrack,
            };
        }
        if (BtnSyncPreview != null)
        {
            BtnSyncPreview.IsVisible = s.IsHost;
            BtnSyncPreview.IsEnabled = s.IsHost && s.HasTrack && s.Transport != SyncTransport.Playing;
        }
        bool hostCanStop = s.IsHost && s.Transport is SyncTransport.Playing or SyncTransport.Paused;
        if (BtnSyncStop != null)
        {
            BtnSyncStop.IsVisible = hostCanStop;
            BtnSyncStop.IsEnabled = hostCanStop;
        }
        if (TxtSyncMemberControl != null) TxtSyncMemberControl.IsVisible = !s.IsHost;
        if (TxtSyncHint != null) TxtSyncHint.Text = SyncHintText(s);
    }

    private static string SyncHintText(SyncUiState s)
    {
        switch (s.Transport)
        {
            case SyncTransport.Playing when s.LeadIn:
                return "倒数中，请切到目标窗口（试听测试无需切窗）。";
            case SyncTransport.Playing:
                return s.IsHost ? "演奏中，可随时点「暂停」或「停止」。" : "演奏中，由房主控制暂停与停止。";
            case SyncTransport.Paused:
                return s.IsHost ? "已暂停，点「▶ 继续」接着弹，或点「停止」。" : "已暂停，等房主继续。";
            case SyncTransport.Stopped:
                return s.IsHost ? "已停止，点「▶ 重新开始」再来一轮。" : "已停止，等房主重新开始。";
        }

        if (!s.HasTrack) return "第一步：点右侧「选择 MIDI…」选一首和朋友一样的曲子。";
        if (!s.IsHost) return "选好声部后勾选「我准备好了」，等房主点开始或试听测试。";
        if (s.Peers < 2) return "点上方「复制邀请码」发给朋友；也可以先点「试听测试」听一下效果。";
        if (s.Ready < s.Peers) return $"还有 {s.Peers - s.Ready} 人未准备（{s.NotReadyNames}），准备好后点「开始合奏」。";
        return "全员已准备！可先点「试听测试」确认同步，或直接点「开始合奏」。";
    }

    private void SaySync(string message)
    {
        if (TxtSyncJoinHint != null) TxtSyncJoinHint.Text = message;
        else if (message.Length > 0) _mainWindow?.InsertSyncLogForSettings("远程同演：" + message);
    }

    private void StartSyncUiTimer()
    {
        _syncUiTimer?.Stop();
        _syncUiTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _syncUiTimer.Tick += (_, _) => RefreshSyncUi();
        _syncUiTimer.Start();
    }

    private void StopSyncUiTimer()
    {
        _syncUiTimer?.Stop();
        _syncUiTimer = null;
    }

    private void PushMaskToMainWindow()
    {
        var session = _sync;
        if (session == null)
        {
            _mainWindow?.ClearSyncMaskForSettings();
            return;
        }
        int localTranspose = _mainWindow?.LocalTransposeForSettings ?? 0;
        _mainWindow?.ApplySyncMaskForSettings(ParseVoices(session.SelfVoice), localTranspose);
    }

    internal void FillSyncPageForDev(string state = "idle")
    {
        if (state.Equals("scheduled", StringComparison.OrdinalIgnoreCase))
        {
            SetMode(online: false);
            FillSchedulePageForDev();
            return;
        }
        if (state.Equals("armtest", StringComparison.OrdinalIgnoreCase))
        {
            SetMode(online: false);
            FillScheduleArmTestForDev();
            return;
        }
        if (state.Equals("lobby", StringComparison.OrdinalIgnoreCase))
        {
            SetMode(online: true);
            if (SyncLobbyPanel != null) SyncLobbyPanel.IsVisible = true;
            if (SyncRoomPanel != null) SyncRoomPanel.IsVisible = false;
            return;
        }

        SetMode(online: true);
        bool isHost = true;
        string name = state;
        int colon = state.IndexOf(':');
        if (colon >= 0)
        {
            isHost = !state[..colon].Equals("member", StringComparison.OrdinalIgnoreCase);
            name = state[(colon + 1)..];
        }

        var transport = name.ToLowerInvariant() switch
        {
            "playing" => SyncTransport.Playing,
            "paused" => SyncTransport.Paused,
            "stopped" => SyncTransport.Stopped,
            _ => SyncTransport.Idle,
        };

        if (SyncLobbyPanel != null) SyncLobbyPanel.IsVisible = false;
        if (SyncRoomPanel != null) SyncRoomPanel.IsVisible = true;
        if (TxtSyncRoomBadge != null) TxtSyncRoomBadge.Text = "房间：小明的琴房";
        if (TxtSyncConnPill != null) TxtSyncConnPill.Text = "3 人在线";
        if (BtnSyncCopyInvite != null) BtnSyncCopyInvite.IsVisible = isHost;
        if (RowSyncCountdown != null) RowSyncCountdown.IsVisible = isHost;
        if (TxtSyncMemberHeader != null) TxtSyncMemberHeader.Text = "房间成员 (3)";
        if (TxtSyncReadyCount != null) TxtSyncReadyCount.Text = "2/3 已准备";
        if (TxtSyncTrack != null) TxtSyncTrack.Text = "夜曲 Op.9 No.2.mid";
        if (ChkSyncReady != null) ChkSyncReady.IsChecked = true;
        if (CmbSyncCountdown != null) CmbSyncCountdown.SelectedIndex = 1;

        ApplySyncTransportUi(new SyncUiState
        {
            IsHost = isHost,
            Transport = transport,
            HasTrack = true,
            Peers = 3,
            Ready = 2,
            NotReadyNames = "老王",
            CountdownSec = 3,
        });

        _syncPeerRows.Clear();
        _syncPeerRows.Add(new SyncPeerRow { Mark = "●", Initial = "明", Name = "小明（我）", Voices = "声部 1、3", ReadyText = "已准备" });
        _syncPeerRows.Add(new SyncPeerRow { Mark = "", Initial = "红", Name = "小红", Voices = "声部 2、4", ReadyText = "已准备" });
        _syncPeerRows.Add(new SyncPeerRow { Mark = "", Initial = "王", Name = "老王", Voices = "未选声部", ReadyText = "未准备" });

        _syncVoiceRows.Clear();
        string[] names = { "主旋律", "和声", "贝斯", "鼓" };
        for (int v = 0; v < names.Length; v++)
        {
            _syncVoiceRows.Add(new SyncVoiceRow
            {
                Index = v,
                Label = $"{v + 1}. {names[v]}",
                IsMine = v == 0 || v == 2,
                Tip = "勾上即由你弹奏这个声部",
            });
        }
    }
}

public sealed class SyncPeerRow
{
    public string Mark { get; init; } = "";
    public string Initial { get; init; } = "?";
    public string Name { get; init; } = "";
    public string Voices { get; init; } = "";
    public string Transpose { get; init; } = "";
    public string ReadyText { get; init; } = "";
}

public sealed class SyncVoiceRow
{
    public int Index { get; init; }
    public string Label { get; init; } = "";
    public bool IsMine { get; set; }
    public string Tip { get; init; } = "";
}
