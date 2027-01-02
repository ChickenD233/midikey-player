using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace MidiKeyPlayer.Engine;

internal sealed class SyncRelay : IDisposable
{
    public event Action<SyncConnState>? ConnectionChanged;

    public event Action<SyncRelayMode>? ModeChanged;

    public event Action<SyncMessage>? MessageReceived;

    public event Action<string>? Log;

    public event Action<string>? Faulted;

    private const int MaxReconnect = 10;
    private const int LongPollWaitSec = 12;
    private const int ShortPollIntervalMs = 1000;

    private readonly SyncRoomInfo _room;
    private readonly string _peerId;
    private readonly string _name;
    private string _voice;
    private string _keymap;
    private string _fp;
    private int _xpose;

    private readonly HttpClient _http;
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private SyncConnState _conn = SyncConnState.Offline;
    private SyncRelayMode _mode = SyncRelayMode.LongPoll;
    private int _reconnectCount;
    private int _generation;
    private int _longPollFailures;

    private string _token = "";
    private int _seq;

    internal SyncRelay(SyncRoomInfo room, string peerId, string name, string voice, string keymap, string fp, int xpose)
    {
        _room = room;
        _peerId = peerId;
        _name = name;
        _voice = voice;
        _keymap = keymap;
        _fp = fp;
        _xpose = xpose;
        _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(25),
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("MidiKeyPlayer-Sync/1.0");
    }

    internal SyncConnState Connection => _conn;
    internal SyncRelayMode Mode => _mode;
    internal bool IsOnline => _conn == SyncConnState.Online;

    public void Connect(string voice, string keymap, string fp, int xpose)
    {
        _voice = voice;
        _keymap = keymap;
        _fp = fp;
        _xpose = xpose;
        _reconnectCount = 0;
        _longPollFailures = 0;
        SetMode(SyncRelayMode.LongPoll);
        _ = ConnectLoopAsync();
    }

    internal void Send(SyncMessage msg)
    {
        string token = _token;
        if (_conn != SyncConnState.Online || token.Length == 0)
        {
            Log?.Invoke("远程同演：还没连上，这条操作没发出去。");
            return;
        }

        if (msg.T == SyncKind.Voice && msg.Voice != null) _voice = msg.Voice;
        if (msg.T == SyncKind.Keymap && msg.Keymap != null) _keymap = msg.Keymap;
        if (msg.T == SyncKind.Fp && msg.Fp != null) _fp = msg.Fp;
        if (msg.T == SyncKind.Xpose && msg.Xpose.HasValue) _xpose = msg.Xpose.Value;

        msg.Id = _peerId;
        msg.Token = token;
        _ = SendAsync(msg, token, _cts?.Token ?? CancellationToken.None);
    }

    private async Task SendAsync(SyncMessage msg, string token, CancellationToken ct)
    {
        try
        {
            string url = $"{_room.ApiBaseUrl}?a=send&k={Uri.EscapeDataString(_room.RoomKey)}";
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(msg, SyncJsonContext.Default.SyncMessage);
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new ByteArrayContent(bytes),
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            req.Headers.TryAddWithoutValidation("X-Peer-Token", token);

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                string reason = TryExtractErrorReason(body) ?? $"HTTP {(int)resp.StatusCode}";
                Log?.Invoke($"远程同演：发送失败（{reason}）。");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log?.Invoke($"远程同演：发消息失败。{ex.Message}");
        }
    }

    private async Task ConnectLoopAsync()
    {
        while (_reconnectCount <= MaxReconnect)
        {
            int generation = ++_generation;
            try
            {
                bool fatalReject = await ConnectAndPollOnceAsync(generation).ConfigureAwait(false);
                if (fatalReject || _conn == SyncConnState.Offline) return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Log?.Invoke($"远程同演：连接中断，{ex.Message}");
            }

            if (_conn == SyncConnState.Offline) return;

            _reconnectCount++;
            if (_reconnectCount > MaxReconnect)
            {
                SetConn(SyncConnState.Offline);
                Faulted?.Invoke($"远程同演：重连 {MaxReconnect} 次都失败，已停止。可以点「退出房间」再重进。");
                return;
            }

            SetConn(SyncConnState.Reconnecting);
            int wait = Math.Min(30, 1 << Math.Min(_reconnectCount, 5));
            Log?.Invoke($"远程同演：{wait} 秒后重连（第 {_reconnectCount} 次）。");
            try { await Task.Delay(wait * 1000, _cts?.Token ?? CancellationToken.None).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task<bool> ConnectAndPollOnceAsync(int generation)
    {
        SetConn(SyncConnState.Connecting);
        var cts = new CancellationTokenSource();
        lock (_gate)
        {
            _cts?.Dispose();
            _cts = cts;
        }

        // 1. Join
        string joinUrl = $"{_room.ApiBaseUrl}?a=join&k={Uri.EscapeDataString(_room.RoomKey)}";
        var joinPayload = new SyncMessage
        {
            T = SyncKind.Join,
            Id = _peerId,
            Name = _name,
            Verifier = _room.PasswordVerifier,
            Voice = _voice,
            Keymap = _keymap,
            Fp = _fp,
            Xpose = _xpose,
        };

        byte[] joinBytes = JsonSerializer.SerializeToUtf8Bytes(joinPayload, SyncJsonContext.Default.SyncMessage);
        using (var req = new HttpRequestMessage(HttpMethod.Post, joinUrl)
        {
            Content = new ByteArrayContent(joinBytes),
        })
        {
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                string reason = TryExtractErrorReason(body) ?? $"HTTP {(int)resp.StatusCode}";
                if (resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.BadRequest)
                {
                    SetConn(SyncConnState.Offline);
                    Log?.Invoke($"远程同演：房间拒绝了这次连接（{reason}）。");
                    Faulted?.Invoke($"远程同演：{reason}。");
                    return true;
                }
                throw new HttpRequestException($"中转站返回 {(int)resp.StatusCode}：{reason}");
            }

            var welcome = JsonSerializer.Deserialize(body, SyncJsonContext.Default.SyncMessage);
            if (welcome == null || welcome.T == SyncKind.Error || string.IsNullOrEmpty(welcome.Token))
            {
                string reason = welcome?.Reason ?? "中转站返回格式异常";
                SetConn(SyncConnState.Offline);
                Faulted?.Invoke($"远程同演：{reason}。");
                return true;
            }

            _token = welcome.Token;
            _seq = welcome.Seq ?? 0;
            SetConn(SyncConnState.Online);
            _reconnectCount = 0;
            Log?.Invoke($"远程同演：已连上中转站 {_room.Host}，房间「{_room.RoomName}」。");

            OnMessage(new SyncMessage { T = SyncKind.Welcome, V = welcome.V, Id = _peerId });
            if (welcome.Peers != null)
            {
                OnMessage(new SyncMessage
                {
                    T = SyncKind.Roster,
                    Peers = welcome.Peers,
                    Takeover = welcome.Takeover,
                    HostId = welcome.HostId,
                    Xpose = welcome.Xpose,
                });
            }
        }

        // 2. Poll loop (Long Polling with automatic fallback to 1s Short Polling)
        while (!cts.IsCancellationRequested && _conn == SyncConnState.Online)
        {
            int waitSec = _mode == SyncRelayMode.LongPoll ? LongPollWaitSec : 0;
            string pollUrl = $"{_room.ApiBaseUrl}?a=poll&k={Uri.EscapeDataString(_room.RoomKey)}&pid={Uri.EscapeDataString(_peerId)}&since={_seq}&wait={waitSec}";

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, pollUrl);
                req.Headers.TryAddWithoutValidation("X-Peer-Token", _token);

                using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.NotFound)
                {
                    Log?.Invoke("远程同演：会话已过期，准备重新加入房间。");
                    break;
                }

                if (_mode == SyncRelayMode.LongPoll &&
                    resp.StatusCode is HttpStatusCode.GatewayTimeout or HttpStatusCode.BadGateway or HttpStatusCode.TooManyRequests)
                {
                    NoteLongPollFailure($"HTTP {(int)resp.StatusCode}");
                    await Task.Delay(ShortPollIntervalMs, cts.Token).ConfigureAwait(false);
                    continue;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    throw new HttpRequestException($"轮询返回 HTTP {(int)resp.StatusCode}");
                }

                string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                var batch = JsonSerializer.Deserialize(body, SyncJsonContext.Default.SyncPollResponse);
                if (batch != null)
                {
                    if (batch.T == SyncKind.Error)
                    {
                        Log?.Invoke($"远程同演：轮询报错（{batch.Reason}）。");
                        break;
                    }
                    if (batch.Seq > _seq) _seq = batch.Seq;
                    if (batch.Events != null)
                    {
                        foreach (var ev in batch.Events) OnMessage(ev);
                    }
                }

                if (_mode == SyncRelayMode.LongPoll)
                {
                    _longPollFailures = 0;
                }
                else
                {
                    await Task.Delay(ShortPollIntervalMs, cts.Token).ConfigureAwait(false);
                }
            }
            catch (TaskCanceledException) when (!cts.IsCancellationRequested)
            {
                if (_mode == SyncRelayMode.LongPoll)
                {
                    NoteLongPollFailure("请求超时");
                    await Task.Delay(ShortPollIntervalMs, cts.Token).ConfigureAwait(false);
                }
                else
                {
                    throw;
                }
            }
        }

        if (generation == _generation && _conn != SyncConnState.Offline)
            SetConn(SyncConnState.Reconnecting);
        return false;
    }

    private void NoteLongPollFailure(string detail)
    {
        _longPollFailures++;
        if (_longPollFailures >= 2 && _mode == SyncRelayMode.LongPoll)
        {
            SetMode(SyncRelayMode.ShortPoll);
            Log?.Invoke($"远程同演：长轮询受限（{detail}），已自动降级为 1 秒短轮询。");
        }
    }

    private static string? TryExtractErrorReason(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            var err = JsonSerializer.Deserialize(body, SyncJsonContext.Default.SyncMessage);
            if (!string.IsNullOrWhiteSpace(err?.Reason)) return err.Reason;
        }
        catch
        {
        }
        return null;
    }

    private void OnMessage(SyncMessage msg)
    {
        if (msg.T == SyncKind.Closed)
        {
            SetConn(SyncConnState.Offline);
            _token = "";
            lock (_gate)
            {
                try { _cts?.Cancel(); } catch { }
                _cts = null;
            }
            string reason = string.IsNullOrWhiteSpace(msg.Reason) ? "房主已关闭房间" : msg.Reason!;
            Log?.Invoke($"远程同演：{reason}。");
            MessageReceived?.Invoke(msg);
            Faulted?.Invoke($"远程同演：{reason}。");
            return;
        }
        if (msg.T == SyncKind.Error)
        {
            Log?.Invoke($"远程同演：房间拒绝了这次连接（{msg.Reason}）。");
            Faulted?.Invoke($"远程同演：{msg.Reason}。");
            return;
        }
        MessageReceived?.Invoke(msg);
    }

    public void Disconnect(bool closeRoom = false)
    {
        string token = _token;
        SetConn(SyncConnState.Offline);
        _token = "";

        lock (_gate)
        {
            try { _cts?.Cancel(); } catch { }
            _cts = null;
        }

        if (token.Length > 0)
        {
            var leaveMsg = new SyncMessage
            {
                T = SyncKind.Leave,
                Id = _peerId,
                Token = token,
                CloseRoom = closeRoom ? true : null,
            };
            try
            {
                using var shortCts = new CancellationTokenSource(1200);
                SendAsync(leaveMsg, token, shortCts.Token).GetAwaiter().GetResult();
            }
            catch
            {
            }
        }
    }

    public void Dispose()
    {
        Disconnect(closeRoom: false);
        try { _http.Dispose(); } catch { }
    }

    private void SetConn(SyncConnState state)
    {
        if (_conn == state) return;
        _conn = state;
        ConnectionChanged?.Invoke(state);
    }

    private void SetMode(SyncRelayMode mode)
    {
        if (_mode == mode) return;
        _mode = mode;
        ModeChanged?.Invoke(mode);
    }
}

internal enum SyncConnState
{
    Offline = 0,
    Connecting = 1,
    Online = 2,
    Reconnecting = 3,
}

internal enum SyncRelayMode
{
    LongPoll = 0,
    ShortPoll = 1,
}
