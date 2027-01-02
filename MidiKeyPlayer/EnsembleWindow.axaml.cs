using System.Collections.ObjectModel;
using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using MidiKeyPlayer.Engine;

namespace MidiKeyPlayer;

public partial class EnsembleWindow : Window
{
    private MainWindow? _mainWindow;
    private SyncSession? _sync;

    private readonly ObservableCollection<SyncPeerRow> _syncPeerRows = new();
    private readonly ObservableCollection<SyncVoiceRow> _syncVoiceRows = new();
    private IReadOnlyList<string> _keymapNames = Array.Empty<string>();

    private DispatcherTimer? _syncUiTimer;
    private string _syncFingerprint = "";
    private string _savedLocalKeymap = "";
    private string _lastOptimalHint = "";
    private string _lastPeerRenderKey = "";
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

        _keymapNames = KeymapProfile.ListSchemeNames();
        if (CmbSyncKeymap != null)
        {
            _syncUiUpdating = true;
            CmbSyncKeymap.ItemsSource = _keymapNames;
            CmbSyncKeymap.SelectedItem = _mainWindow?.SyncKeymapNameForSettings;
            _syncUiUpdating = false;
        }

        var cfg = _mainWindow?.SyncConfigForSettings;
        if (cfg != null)
        {
            if (TxtSyncName != null && cfg.SyncPeerName.Length > 0) TxtSyncName.Text = cfg.SyncPeerName;
            string savedHost = SyncRoomInfo.NormalizeHost(cfg.SyncBroker);
            if (savedHost.EndsWith(".workers.dev", StringComparison.OrdinalIgnoreCase)
                || string.Equals(savedHost, SyncRoomInfo.DefaultRelayHost, StringComparison.OrdinalIgnoreCase))
            {
                savedHost = "";
                cfg.SyncBroker = SyncRoomInfo.DefaultRelayHost;
            }
            if (TxtSyncBroker != null) TxtSyncBroker.Text = savedHost;
            if (TxtSyncRoom != null && cfg.SyncRoomName.Length > 0) TxtSyncRoom.Text = cfg.SyncRoomName;
            if (CmbSyncCountdown != null)
                CmbSyncCountdown.SelectedIndex = Math.Clamp(cfg.SyncCountdownIndex, 0, 5);
        }
        if (CmbSyncCountdown != null && CmbSyncCountdown.SelectedIndex < 0) CmbSyncCountdown.SelectedIndex = 2;
        UpdateRelayPillText();
        RefreshSyncUi();
    }

    private void UpdateRelayPillText()
    {
        if (TxtRelayPill == null) return;
        string host = SyncRoomInfo.NormalizeHost(TxtSyncBroker?.Text);
        bool isDefault = host.Length == 0
                         || string.Equals(host, SyncRoomInfo.DefaultRelayHost, StringComparison.OrdinalIgnoreCase);
        TxtRelayPill.Text = isDefault ? "服务器：默认" : $"服务器：{host}";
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
        if (TxtSyncBroker != null) TxtSyncBroker.Text = "";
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
        if (hadRoom)
        {
            _mainWindow?.ClearSyncMaskForSettings();
            if (_savedLocalKeymap.Length > 0)
            {
                _mainWindow?.ApplySyncKeymapForSettings(_savedLocalKeymap);
                _savedLocalKeymap = "";
            }
        }
        _lastOptimalHint = "";
        _lastPeerRenderKey = "";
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
        if (_sync != null)
        {
            if (fp.Length > 0)
            {
                int curCount = _mainWindow?.SyncVoiceCountForSettings() ?? 0;
                if (changed || curCount == 0)
                    _mainWindow?.PrepareSyncTracksForSettings();

                if (!_sync.HostTakeover && _sync.SelfVoice.Length == 0 && (_mainWindow?.SyncVoiceCountForSettings() ?? 0) > 0)
                {
                    _sync.SetSelfVoice("1");
                    PushMaskToMainWindow();
                }
            }
            if (changed) _sync.SetSelfFp(fp);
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
        bool takeover = session.HostTakeover;
        bool memberLocked = takeover && !isHost;

        // 成员在房主接管模式下自动同步房主指定的乐器（键位）
        if (memberLocked && !string.IsNullOrEmpty(session.SelfKeymap))
        {
            _mainWindow?.ApplySyncKeymapForSettings(session.SelfKeymap);
        }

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
        if (ChkSyncTakeover != null)
        {
            ChkSyncTakeover.IsVisible = isHost;
            _syncUiUpdating = true;
            ChkSyncTakeover.IsChecked = takeover;
            _syncUiUpdating = false;
        }
        if (HostTakeoverTools != null) HostTakeoverTools.IsVisible = isHost && takeover;
        if (RowSyncCountdown != null) RowSyncCountdown.IsVisible = isHost;
        if (TxtTakeoverBadge != null) TxtTakeoverBadge.IsVisible = takeover;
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

        if (CmbSyncKeymap != null)
        {
            _syncUiUpdating = true;
            string curKm = !string.IsNullOrEmpty(session.SelfKeymap)
                ? session.SelfKeymap
                : (_mainWindow?.SyncKeymapNameForSettings ?? "");
            CmbSyncKeymap.SelectedItem = curKm;
            CmbSyncKeymap.IsEnabled = !memberLocked;
            _syncUiUpdating = false;
        }

        int shownXpose = session.SelfTranspose;
        if (TxtSyncTranspose != null) TxtSyncTranspose.Text = shownXpose > 0 ? $"+{shownXpose}" : shownXpose.ToString();
        if (SliderSyncTranspose != null)
        {
            _syncUiUpdating = true;
            if (Math.Abs(SliderSyncTranspose.Value - shownXpose) > 0.5)
                SliderSyncTranspose.Value = shownXpose;
            SliderSyncTranspose.IsEnabled = isHost || !takeover;
            _syncUiUpdating = false;
        }
        if (BtnSyncBestTranspose != null)
            BtnSyncBestTranspose.IsEnabled = _syncFingerprint.Length > 0 && (isHost || !takeover);

        if (SyncVoiceList != null) SyncVoiceList.IsEnabled = !memberLocked;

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

    private IBrush VoiceBrushFor(string voiceText)
    {
        var voices = ParseVoices(voiceText);
        int idx = voices.Count > 0 ? voices[0] : -1;
        return _mainWindow?.VoiceColorBrushForSettings(idx) ?? Brushes.Gray;
    }

    private List<string> BuildHostVoiceOptions()
    {
        var opts = new List<string> { "声部：未选" };
        int count = _mainWindow?.SyncVoiceCountForSettings() ?? 0;
        for (int v = 0; v < count; v++)
        {
            string name = _mainWindow?.SyncVoiceNameForSettings(v) ?? $"声部 {v + 1}";
            opts.Add($"{v + 1}. {name}");
        }
        if (count > 1) opts.Add("全部声部");
        return opts;
    }

    private void RebuildSyncPeerRows()
    {
        if (_sync == null) return;
        var peers = _sync.SnapshotPeers();
        string selfId = _sync.PeerId;
        bool canHostEdit = _sync.IsHost && _sync.HostTakeover;
        string hostFp = "";
        foreach (var p in peers)
        {
            if (p.Id == _sync.HostId || (_sync.IsHost && p.Id == selfId))
            {
                hostFp = p.Fp;
                break;
            }
        }
        if (hostFp.Length == 0 && _sync.IsHost) hostFp = _syncFingerprint;

        var voiceOptions = canHostEdit ? BuildHostVoiceOptions() : new List<string>();
        int voiceCount = _mainWindow?.SyncVoiceCountForSettings() ?? 0;

        var keySb = new System.Text.StringBuilder();
        keySb.Append(canHostEdit).Append('|').Append(voiceCount).Append('|').Append(hostFp);
        foreach (var p in peers)
            keySb.Append(';').Append(p.Id).Append('|').Append(p.Name).Append('|').Append(p.Voice)
                 .Append('|').Append(p.Keymap).Append('|').Append(p.Fp).Append('|').Append(p.Ready);
        string renderKey = keySb.ToString();
        if (renderKey == _lastPeerRenderKey) return;
        _lastPeerRenderKey = renderKey;

        _syncUiUpdating = true;
        _syncPeerRows.Clear();
        foreach (var p in peers)
        {
            string rawName = string.IsNullOrWhiteSpace(p.Name) ? "无名" : p.Name;
            string initial = rawName.Substring(0, 1);
            string voiceDesc = p.Voice.Length > 0 ? $"声部 {p.Voice}" : "未选声部";
            string kmDesc = p.Keymap.Length > 0 ? p.Keymap : "默认乐器";
            bool mismatch = hostFp.Length > 0 && p.Fp.Length > 0 && !string.Equals(p.Fp, hostFp, StringComparison.OrdinalIgnoreCase);

            int selVoiceIdx = 0;
            if (canHostEdit)
            {
                var pv = ParseVoices(p.Voice);
                if (voiceCount > 1 && pv.Count == voiceCount) selVoiceIdx = voiceOptions.Count - 1;
                else if (pv.Count > 0 && pv[0] >= 0 && pv[0] < voiceCount) selVoiceIdx = pv[0] + 1;
            }

            _syncPeerRows.Add(new SyncPeerRow
            {
                PeerId = p.Id,
                Mark = p.Id == selfId ? "●" : "",
                Initial = initial,
                Name = rawName + (p.Id == selfId ? "（我）" : ""),
                Voices = voiceDesc,
                Summary = $"{voiceDesc} · {kmDesc}",
                ReadyText = p.Ready ? "已准备" : "未准备",
                VoiceBrush = VoiceBrushFor(p.Voice),
                SongMismatch = mismatch,
                CanHostEdit = canHostEdit,
                KeymapOptions = _keymapNames,
                SelectedKeymap = p.Keymap.Length > 0 ? p.Keymap : (_keymapNames.Count > 0 ? _keymapNames[0] : ""),
                VoiceOptions = voiceOptions,
                SelectedVoiceIndex = selVoiceIdx,
            });
        }
        _syncUiUpdating = false;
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
                ColorBrush = _mainWindow?.VoiceColorBrushForSettings(v) ?? Brushes.Gray,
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
        _lastOptimalHint = "";

        _savedLocalKeymap = _mainWindow?.SyncKeymapNameForSettings ?? "";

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
        int localXpose = _mainWindow?.LocalTransposeForSettings ?? 0;
        session.Connect(initialVoice, _savedLocalKeymap, _syncFingerprint, localXpose);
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
        => index switch { 0 => 0, 1 => 2, 2 => 3, 3 => 5, 4 => 10, 5 => 15, _ => 3 };

    private void SyncCountdown_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncUiUpdating) return;
        int sec = CountdownFromIndex(CmbSyncCountdown?.SelectedIndex ?? 2);
        if (_sync != null) _sync.CountdownSec = sec;
        var cfg = _mainWindow?.SyncConfigForSettings;
        if (cfg != null)
        {
            cfg.SyncCountdownIndex = Math.Clamp(CmbSyncCountdown?.SelectedIndex ?? 2, 0, 5);
            _mainWindow?.SaveConfigForSettings();
        }
        RefreshSyncUi();
    }

    private void SyncKeymap_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncUiUpdating || _sync == null) return;
        if (CmbSyncKeymap?.SelectedItem is not string km || km.Length == 0) return;
        _mainWindow?.ApplySyncKeymapForSettings(km);
        _sync.SetSelfKeymap(km);
        if (_sync.IsHost && _sync.HostTakeover)
            _sync.HostAssignPeer(_sync.PeerId, null, km);
        _lastPeerRenderKey = "";
        RefreshSyncUi();
    }

    private void SyncTakeover_Click(object? sender, RoutedEventArgs e)
    {
        if (_syncUiUpdating || _sync is not { IsHost: true }) return;
        _sync.HostSetTakeover(ChkSyncTakeover?.IsChecked == true);
        RefreshSyncUi();
    }

    private void SyncAutoAssign_Click(object? sender, RoutedEventArgs e)
    {
        if (_sync is not { IsHost: true, HostTakeover: true } session) return;
        int voiceCount = _mainWindow?.SyncVoiceCountForSettings() ?? 0;
        var peers = session.SnapshotPeers();
        if (voiceCount == 0 || peers.Count == 0)
        {
            _lastOptimalHint = "请先导入带声轨的 MIDI 曲子，再一键分声部。";
            RefreshSyncUi();
            return;
        }

        var buckets = new List<int>[peers.Count];
        for (int i = 0; i < peers.Count; i++) buckets[i] = new List<int>();
        for (int v = 0; v < voiceCount; v++)
            buckets[v % peers.Count].Add(v);

        for (int i = 0; i < peers.Count; i++)
        {
            string voiceStr = FormatVoices(buckets[i]);
            session.HostAssignPeer(peers[i].Id, voiceStr, null);
        }
        PushMaskToMainWindow();
        _lastOptimalHint = $"已将 {voiceCount} 个声部自动分给 {peers.Count} 位成员。";
        RefreshSyncUi();
    }

    private void PeerKeymap_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncUiUpdating || _sync is not { IsHost: true, HostTakeover: true } session) return;
        if (sender is not ComboBox cb || cb.Tag is not string peerId) return;
        if (cb.SelectedItem is not string km || km.Length == 0) return;

        session.HostAssignPeer(peerId, null, km);
        if (peerId == session.PeerId) _mainWindow?.ApplySyncKeymapForSettings(km);
        _lastPeerRenderKey = "";
        RefreshSyncUi();
    }

    private void PeerVoice_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncUiUpdating || _sync is not { IsHost: true, HostTakeover: true } session) return;
        if (sender is not ComboBox cb || cb.Tag is not string peerId) return;
        int idx = cb.SelectedIndex;
        if (idx < 0) return;

        int voiceCount = _mainWindow?.SyncVoiceCountForSettings() ?? 0;
        string voiceStr;
        if (idx == 0) voiceStr = "";
        else if (voiceCount > 1 && idx == voiceCount + 1)
            voiceStr = FormatVoices(Enumerable.Range(0, voiceCount));
        else
            voiceStr = idx.ToString();

        session.HostAssignPeer(peerId, voiceStr, null);
        _lastPeerRenderKey = "";
        PushMaskToMainWindow();
        RefreshSyncUi();
    }

    private void SyncTranspose_Changed(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_syncUiUpdating || _sync == null) return;
        int t = (int)Math.Round(SliderSyncTranspose?.Value ?? 0);
        if (TxtSyncTranspose != null) TxtSyncTranspose.Text = t > 0 ? $"+{t}" : t.ToString();
        _sync.SetSelfTranspose(t);
        PushMaskToMainWindow();
    }

    private void SyncBestTranspose_Click(object? sender, RoutedEventArgs e)
    {
        if (_sync == null || _mainWindow == null) return;
        SyncTrackFromMainWindow();
        if (_syncFingerprint.Length == 0)
        {
            _lastOptimalHint = "请先选一首 MIDI 曲子，再算最优移调。";
            RefreshSyncUi();
            return;
        }

        var assignments = new List<(List<int> Voices, string KeymapName)>();
        var peers = _sync.SnapshotPeers();
        foreach (var p in peers)
        {
            var voices = ParseVoices(p.Voice);
            if (voices.Count == 0) continue;
            string km = p.Keymap.Length > 0 ? p.Keymap : _mainWindow.SyncKeymapNameForSettings;
            assignments.Add((voices, km));
        }

        if (assignments.Count == 0)
        {
            int count = _mainWindow.SyncVoiceCountForSettings();
            if (count > 0)
                assignments.Add((Enumerable.Range(0, count).ToList(), _mainWindow.SyncKeymapNameForSettings));
        }

        var (bestT, playable, total) = _mainWindow.ComputeBestEnsembleTransposeForSettings(assignments);
        _sync.SetSelfTranspose(bestT);
        PushMaskToMainWindow();
        string sign = bestT > 0 ? $"+{bestT}" : bestT.ToString();
        _lastOptimalHint = total > 0
            ? $"已优化移调为 {sign}（调式一致，全场可弹 {playable}/{total} 音）。"
            : $"已设置移调为 {sign}。";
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
            if (TxtSyncHint != null)
            {
                TxtSyncHint.Text = message;
                TxtSyncHint.IsVisible = !string.IsNullOrEmpty(message);
            }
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
            string cd = s.CountdownSec == 0 ? "立即" : $"{s.CountdownSec}s";
            BtnSyncPrimary.Content = s.Transport switch
            {
                SyncTransport.Playing => "⏸ 暂停",
                SyncTransport.Paused => "▶ 继续",
                SyncTransport.Stopped => "▶ 重新开始",
                _ => $"▶ 开始合奏 ({cd})",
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
        if (TxtSyncHint != null)
        {
            string hint = _lastOptimalHint.Length > 0 && s.Transport == SyncTransport.Idle
                ? _lastOptimalHint
                : SyncHintText(s);
            TxtSyncHint.Text = hint;
            TxtSyncHint.IsVisible = hint.Length > 0;
        }
    }

    private static string SyncHintText(SyncUiState s)
    {
        return s.Transport switch
        {
            SyncTransport.Paused => s.IsHost ? "已暂停，点「▶ 继续」或「停止」。" : "已暂停，等房主继续。",
            _ => "",
        };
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
        var selfVoices = ParseVoices(session.SelfVoice);
        var roomSet = new HashSet<int>(selfVoices);
        foreach (var p in session.SnapshotPeers())
        {
            foreach (int v in ParseVoices(p.Voice)) roomSet.Add(v);
        }
        _mainWindow?.ApplySyncMaskForSettings(selfVoices, session.SelfTranspose, roomSet.ToList());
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
        bool takeover = state.Equals("takeover", StringComparison.OrdinalIgnoreCase);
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
        if (ChkSyncTakeover != null) { ChkSyncTakeover.IsVisible = isHost; ChkSyncTakeover.IsChecked = takeover; }
        if (HostTakeoverTools != null) HostTakeoverTools.IsVisible = isHost && takeover;
        if (TxtTakeoverBadge != null) TxtTakeoverBadge.IsVisible = takeover;
        if (RowSyncCountdown != null) RowSyncCountdown.IsVisible = isHost;
        if (TxtSyncMemberHeader != null) TxtSyncMemberHeader.Text = "房间成员 (3)";
        if (TxtSyncReadyCount != null) TxtSyncReadyCount.Text = "2/3 已准备";
        if (TxtSyncTrack != null) TxtSyncTrack.Text = "夜曲 Op.9 No.2.mid";
        if (TxtSyncTranspose != null) TxtSyncTranspose.Text = "+2";
        _syncUiUpdating = true;
        if (SliderSyncTranspose != null) SliderSyncTranspose.Value = 2;
        if (ChkSyncReady != null) ChkSyncReady.IsChecked = true;
        if (CmbSyncCountdown != null) CmbSyncCountdown.SelectedIndex = 2;
        _syncUiUpdating = false;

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

        var vOpts = new List<string> { "声部：未选", "1. 主旋律", "2. 和声", "3. 贝斯", "4. 鼓", "全部声部" };
        _syncPeerRows.Clear();
        _syncPeerRows.Add(new SyncPeerRow
        {
            PeerId = "m1", Mark = "●", Initial = "明", Name = "小明（我）",
            Voices = "声部 1", Summary = "声部 1 · 21 键半音", ReadyText = "已准备",
            VoiceBrush = _mainWindow?.VoiceColorBrushForSettings(0) ?? Brushes.SteelBlue,
            CanHostEdit = takeover, KeymapOptions = _keymapNames, SelectedKeymap = "21 键半音",
            VoiceOptions = vOpts, SelectedVoiceIndex = 1,
        });
        _syncPeerRows.Add(new SyncPeerRow
        {
            PeerId = "m2", Mark = "", Initial = "红", Name = "小红",
            Voices = "声部 2", Summary = "声部 2 · 21 键自然音", ReadyText = "已准备",
            VoiceBrush = _mainWindow?.VoiceColorBrushForSettings(1) ?? Brushes.SeaGreen,
            CanHostEdit = takeover, KeymapOptions = _keymapNames, SelectedKeymap = "21 键自然音",
            VoiceOptions = vOpts, SelectedVoiceIndex = 2,
        });
        _syncPeerRows.Add(new SyncPeerRow
        {
            PeerId = "m3", Mark = "", Initial = "王", Name = "老王",
            Voices = "声部 3", Summary = "声部 3 · 37 键", ReadyText = "未准备",
            VoiceBrush = _mainWindow?.VoiceColorBrushForSettings(2) ?? Brushes.Goldenrod,
            SongMismatch = true,
            CanHostEdit = takeover, KeymapOptions = _keymapNames, SelectedKeymap = _keymapNames.Count > 0 ? _keymapNames[0] : "",
            VoiceOptions = vOpts, SelectedVoiceIndex = 3,
        });

        _syncVoiceRows.Clear();
        string[] names = { "主旋律", "和声", "贝斯", "鼓" };
        for (int v = 0; v < names.Length; v++)
        {
            _syncVoiceRows.Add(new SyncVoiceRow
            {
                Index = v,
                Label = $"{v + 1}. {names[v]}",
                IsMine = v == 0,
                Tip = "勾上即由你弹奏这个声部",
                ColorBrush = _mainWindow?.VoiceColorBrushForSettings(v) ?? Brushes.Gray,
            });
        }
    }
}

public sealed class SyncPeerRow
{
    public string PeerId { get; init; } = "";
    public string Mark { get; init; } = "";
    public string Initial { get; init; } = "?";
    public string Name { get; init; } = "";
    public string Voices { get; init; } = "";
    public string Summary { get; init; } = "";
    public string ReadyText { get; init; } = "";
    public IBrush VoiceBrush { get; init; } = Brushes.Gray;
    public bool SongMismatch { get; init; }
    public bool CanHostEdit { get; init; }
    public IReadOnlyList<string> KeymapOptions { get; init; } = Array.Empty<string>();
    public string SelectedKeymap { get; set; } = "";
    public IReadOnlyList<string> VoiceOptions { get; init; } = Array.Empty<string>();
    public int SelectedVoiceIndex { get; set; }
}

public sealed class SyncVoiceRow
{
    public int Index { get; init; }
    public string Label { get; init; } = "";
    public bool IsMine { get; set; }
    public string Tip { get; init; } = "";
    public IBrush ColorBrush { get; init; } = Brushes.Gray;
}
