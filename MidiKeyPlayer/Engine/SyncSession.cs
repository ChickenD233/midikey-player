using System.Text.Json;

namespace MidiKeyPlayer.Engine;

internal sealed class SyncSession : IDisposable
{

    public event Action<SyncConnState>? ConnectionChanged;
    public event Action? RoomChanged;

    public event Action<double>? StartRequested;
    public event Action<double>? PreviewRequested;
    public event Action? PauseRequested;
    public event Action? ResumeRequested;
    public event Action<double>? SeekRequested;
    public event Action<double>? SpeedRequested;
    public event Action? StopRequested;

    public event Action<string>? Log;
    public event Action<string>? Faulted;

    private readonly SyncRoomInfo _room;
    private readonly string _peerId;
    private readonly string _name;
    private readonly bool _isHost;

    private List<SyncPeerInfo> _peers = new();

    private string _selfVoice = "";
    private string _selfKeymap = "";
    private string _selfFp = "";

    private int _selfTranspose;

    private int? _unifiedTranspose;
    private bool _hostTakeover;
    private string _hostId = "";

    private SyncTransport _transport = SyncTransport.Idle;

    private double _speed = 1.0;
    private int _countdownSec = 3;

    private SyncRelay? _relay;
    private int _selfReadyCount;

    private SyncAnchor _anchor = SyncAnchor.Idle;
    private double _pausedPosition;

    internal SyncSession(SyncRoomInfo room, string peerId, string name, bool isHost)
    {
        _room = room;
        _peerId = peerId;
        _name = name;
        _isHost = isHost;
    }

    internal SyncRoomInfo Room => _room;
    internal string PeerId => _peerId;
    internal string PeerName => _name;
    internal bool IsHost => _isHost;
    internal SyncTransport Transport => _transport;
    internal double Speed => _speed;
    internal SyncConnState Connection => _relay?.Connection ?? SyncConnState.Offline;
    internal SyncRelayMode RelayMode => _relay?.Mode ?? SyncRelayMode.LongPoll;
    internal string InviteText => _room.ToInvite();

    internal string SelfVoice => _selfVoice;
    internal string SelfKeymap => _selfKeymap;
    internal string SelfFp => _selfFp;
    internal bool HostTakeover => _hostTakeover;
    internal string HostId => _hostId;

    internal int SelfTranspose => _unifiedTranspose ?? _selfTranspose;

    internal int? UnifiedTranspose => _unifiedTranspose;

    internal int CountdownSec
    {
        get => _countdownSec;
        set => _countdownSec = Math.Clamp(value, 0, 30);
    }

    internal List<SyncPeerInfo> SnapshotPeers()
    {
        lock (_peers) return new List<SyncPeerInfo>(_peers);
    }

    internal SyncPeerInfo? SelfPeer()
    {
        lock (_peers) return _peers.Find(p => p.Id == _peerId);
    }

    internal double TargetPositionSec => _anchor.PositionNow();

    internal int LeadInMs
    {
        get
        {
            long left = _anchor.AtTickMs - SyncClock.NowMs;
            return left <= 0 ? 0 : (int)left;
        }
    }

    internal void Connect(string voice, string keymap, string fp, int transpose)
    {
        _selfVoice = voice;
        _selfKeymap = keymap;
        _selfFp = fp;
        _selfTranspose = Math.Clamp(transpose, -24, 24);
        var relay = new SyncRelay(_room, _peerId, _name, voice, keymap, fp, _selfTranspose);
        _relay = relay;
        relay.ConnectionChanged += OnConnectionChanged;
        relay.ModeChanged += _ => RoomChanged?.Invoke();
        relay.MessageReceived += OnMessage;
        relay.Log += m => Log?.Invoke(m);
        relay.Faulted += m => Faulted?.Invoke(m);
        relay.Connect(voice, keymap, fp, _selfTranspose);
    }

    private void OnConnectionChanged(SyncConnState state)
    {
        ConnectionChanged?.Invoke(state);
    }

    public void Disconnect()
    {
        var relay = _relay;
        _relay = null;
        if (relay != null)
        {
            relay.Disconnect(closeRoom: _isHost);
            relay.Dispose();
        }
        _anchor = SyncAnchor.Idle;
        _transport = SyncTransport.Idle;
        ConnectionChanged?.Invoke(SyncConnState.Offline);
    }

    public void Dispose() => Disconnect();

    private void OnMessage(SyncMessage msg)
    {
        switch (msg.T)
        {
            case SyncKind.Welcome:
                Log?.Invoke("远程同演：中转站确认了身份。");
                break;

            case SyncKind.Roster:
                if (msg.Peers != null)
                {
                    lock (_peers) _peers = msg.Peers;
                }
                if (msg.Takeover.HasValue) _hostTakeover = msg.Takeover.Value;
                if (!string.IsNullOrEmpty(msg.HostId)) _hostId = msg.HostId!;
                if (msg.Xpose.HasValue) _unifiedTranspose = msg.Xpose.Value;
                if (_hostTakeover && !_isHost)
                {
                    var me = SelfPeer();
                    if (me != null)
                    {
                        _selfVoice = me.Voice;
                        if (!string.IsNullOrEmpty(me.Keymap)) _selfKeymap = me.Keymap;
                    }
                }
                RoomChanged?.Invoke();
                break;

            case SyncKind.Xpose:
                _unifiedTranspose = msg.Xpose ?? 0;
                _selfTranspose = _unifiedTranspose.Value;
                Log?.Invoke($"远程同演：全场移调已同步为 {_unifiedTranspose:+#;-#;0} 半音。");
                RoomChanged?.Invoke();
                break;

            case SyncKind.Start:
                ApplyStart(msg);
                break;

            case SyncKind.Pause:
                ApplyPause();
                break;

            case SyncKind.Stop:
                _anchor = SyncAnchor.Idle;
                _pausedPosition = 0;
                _transport = SyncTransport.Stopped;
                RoomChanged?.Invoke();
                StopRequested?.Invoke();
                break;

            case SyncKind.Closed:
                _anchor = SyncAnchor.Idle;
                _pausedPosition = 0;
                _transport = SyncTransport.Idle;
                lock (_peers) _peers = new List<SyncPeerInfo>();
                RoomChanged?.Invoke();
                StopRequested?.Invoke();
                break;
        }
    }

    private void ApplyStart(SyncMessage msg)
    {
        int delayMs = msg.DelayMs ?? 3000;
        double position = msg.PositionSec ?? 0;
        long sentAt = msg.SentAt ?? 0;
        _speed = 1.0;

        int remaining = RemainingDelayCore(delayMs, sentAt, SyncClock.NowMs);
        _anchor = new SyncAnchor
        {
            PositionSec = position,
            AtTickMs = SyncClock.NowMs + Math.Max(0, remaining),
            Speed = _speed,
            Valid = true,
        };
        _transport = SyncTransport.Playing;
        RoomChanged?.Invoke();

        if (msg.Preview == true) PreviewRequested?.Invoke(position);
        else StartRequested?.Invoke(position);
    }

    internal static int RemainingDelayCore(int delayMs, long sentTickMs, long nowTickMs)
    {
        if (sentTickMs <= 0) return Math.Max(0, delayMs);   
        long transit = nowTickMs - sentTickMs;
        if (transit < 0) transit = 0;                        
        return (int)Math.Max(0, delayMs - transit);
    }

    private void ApplyPause()
    {
        _pausedPosition = TargetPositionSec;
        _anchor = SyncAnchor.Idle;
        _transport = SyncTransport.Paused;
        RoomChanged?.Invoke();
        PauseRequested?.Invoke();
    }

    internal void SetSelfVoice(string voice)
    {
        if (voice == _selfVoice) return;
        _selfVoice = voice;
        lock (_peers)
        {
            var me = _peers.Find(p => p.Id == _peerId);
            if (me != null) me.Voice = voice;
        }
        _relay?.Send(new SyncMessage { T = SyncKind.Voice, Voice = voice });
    }

    internal void SetSelfKeymap(string keymap)
    {
        if (keymap == _selfKeymap) return;
        _selfKeymap = keymap;
        lock (_peers)
        {
            var me = _peers.Find(p => p.Id == _peerId);
            if (me != null) me.Keymap = keymap;
        }
        _relay?.Send(new SyncMessage { T = SyncKind.Keymap, Keymap = keymap });
    }

    internal void SetSelfFp(string fp)
    {
        if (fp == _selfFp) return;
        _selfFp = fp;
        lock (_peers)
        {
            var me = _peers.Find(p => p.Id == _peerId);
            if (me != null) me.Fp = fp;
        }
        _relay?.Send(new SyncMessage { T = SyncKind.Fp, Fp = fp });
    }

    internal void HostSetTakeover(bool on)
    {
        if (!_isHost) return;
        _hostTakeover = on;
        _relay?.Send(new SyncMessage { T = SyncKind.Takeover, On = on });
        RoomChanged?.Invoke();
    }

    internal void HostAssignPeer(string targetId, string? voice, string? keymap)
    {
        if (!_isHost || string.IsNullOrEmpty(targetId)) return;
        if (targetId == _peerId)
        {
            if (voice != null) _selfVoice = voice;
            if (keymap != null) _selfKeymap = keymap;
        }
        lock (_peers)
        {
            var target = _peers.Find(p => p.Id == targetId);
            if (target != null)
            {
                if (voice != null) target.Voice = voice;
                if (keymap != null) target.Keymap = keymap;
            }
        }
        _relay?.Send(new SyncMessage
        {
            T = SyncKind.Assign,
            TargetId = targetId,
            Voice = voice,
            Keymap = keymap,
        });
    }

    internal void SetSelfTranspose(int semitones)
    {
        int t = Math.Clamp(semitones, -24, 24);
        if (t == _selfTranspose && _unifiedTranspose == t) return;
        _selfTranspose = t;
        if (_isHost)
        {
            _unifiedTranspose = t;
            _relay?.Send(new SyncMessage { T = SyncKind.Xpose, Xpose = t });
        }
        RoomChanged?.Invoke();
    }

    internal void SetSelfReady(bool ready)
    {
        int want = ready ? 1 : 0;
        if (want == _selfReadyCount) return;
        _selfReadyCount = want;
        _relay?.Send(new SyncMessage { T = SyncKind.Ready, On = ready });
    }

    internal void HostSetUnifiedTranspose(int? semitones)
    {
        if (!_isHost) return;
        _relay?.Send(new SyncMessage { T = SyncKind.Xpose, Xpose = semitones });
    }

    internal void HostStart(double positionSec, bool preview = false)
    {
        if (!_isHost) return;
        int delayMs = _countdownSec * 1000;
        long sentAt = SyncClock.NowMs;

        _anchor = new SyncAnchor
        {
            PositionSec = positionSec,
            AtTickMs = sentAt + delayMs,
            Speed = _speed,
            Valid = true,
        };
        _transport = SyncTransport.Playing;

        _relay?.Send(new SyncMessage
        {
            T = SyncKind.Start,
            DelayMs = delayMs,
            PositionSec = positionSec,
            SentAt = sentAt,
            Preview = preview ? true : null,
        });
        RoomChanged?.Invoke();
        FireAfterDelay(delayMs, () =>
        {
            if (preview) PreviewRequested?.Invoke(positionSec);
            else StartRequested?.Invoke(positionSec);
        });
    }

    private void FireAfterDelay(int delayMs, Action action)
    {
        if (delayMs <= 0) { action(); return; }
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(delayMs).ConfigureAwait(false); }
            catch { return; }
            action();
        });
    }

    internal void HostPause()
    {
        if (!_isHost) return;
        double pos = TargetPositionSec;
        _pausedPosition = pos;
        _anchor = SyncAnchor.Idle;
        _transport = SyncTransport.Paused;
        _relay?.Send(new SyncMessage { T = SyncKind.Pause });
        RoomChanged?.Invoke();
        PauseRequested?.Invoke();
    }

    internal void HostStop()
    {
        if (!_isHost) return;
        _anchor = SyncAnchor.Idle;
        _pausedPosition = 0;
        _transport = SyncTransport.Stopped;
        _relay?.Send(new SyncMessage { T = SyncKind.Stop });
        RoomChanged?.Invoke();
        StopRequested?.Invoke();
    }

    internal void HostResume(double positionSec)
    {
        if (!_isHost) return;
        int delayMs = _countdownSec * 1000;
        _anchor = new SyncAnchor
        {
            PositionSec = positionSec,
            AtTickMs = SyncClock.NowMs + delayMs,
            Speed = _speed,
            Valid = true,
        };
        _transport = SyncTransport.Playing;
        _relay?.Send(new SyncMessage { T = SyncKind.Start, DelayMs = delayMs, PositionSec = positionSec });
        RoomChanged?.Invoke();
        FireAfterDelay(delayMs, () => ResumeRequested?.Invoke());
    }

    internal void HostSeek(double positionSec)
    {
        if (!_isHost) return;
        _anchor = SyncAnchor.At(positionSec, _speed);
        _transport = SyncTransport.Playing;
        _relay?.Send(new SyncMessage { T = SyncKind.Start, DelayMs = 0, PositionSec = positionSec });
        RoomChanged?.Invoke();
        SeekRequested?.Invoke(positionSec);
    }

    internal void HostSetSpeed(double speed)
    {
        if (!_isHost) return;
        _speed = Math.Clamp(speed, 0.1, 4.0);
        if (_transport == SyncTransport.Playing) _anchor = _anchor.WithSpeed(_speed);
        RoomChanged?.Invoke();
        SpeedRequested?.Invoke(_speed);
    }

    internal bool AllReady()
    {
        lock (_peers)
        {
            if (_peers.Count < 2) return false;
            foreach (var p in _peers) if (!p.Ready) return false;
        }
        return true;
    }

    internal string DescribeSelf()
    {
        string voice = _selfVoice.Length > 0 ? _selfVoice : "（未选）";
        return $"声部 {voice}　移调 {SelfTranspose:+#;-#;0}";
    }
}

internal enum SyncTransport
{
    Idle = 0,       
    Playing = 2,
    Paused = 3,
    Stopped = 4,
}
