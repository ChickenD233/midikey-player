using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace MidiKeyPlayer.Engine;

internal readonly record struct TimeCalibration(string Server, double OffsetMs, double RttMs);

/// <summary>
/// 用 SNTP（UDP 123）问一个标准时间。
/// 只需要一次对准，不发心跳，也不维持连接。
/// </summary>
internal static class NetworkTime
{
    internal static readonly string[] Servers =
    {
        "ntp.aliyun.com",
        "time.cloudflare.com",
        "time.windows.com",
        "pool.ntp.org",
    };

    internal const int NtpPort = 123;
    internal const int PerQueryTimeoutMs = 1200;
    internal const int TotalTimeoutMs = 4500;
    internal const double NtpEpochOffsetSeconds = 2_208_988_800.0;

    internal static Task<TimeCalibration?> CalibrateAsync(CancellationToken ct)
        => CalibrateAsync(ct, Servers);

    internal static async Task<TimeCalibration?> CalibrateAsync(CancellationToken ct, string[] servers)
    {
        using var total = CancellationTokenSource.CreateLinkedTokenSource(ct);
        total.CancelAfter(TotalTimeoutMs);
        foreach (string server in servers)
        {
            if (total.IsCancellationRequested) break;
            try
            {
                TimeCalibration? first = await QueryAsync(server, total.Token).ConfigureAwait(false);
                if (first == null) continue;

                // 同一个服务器再问一次，取往返更短的那份。
                TimeCalibration best = first.Value;
                try
                {
                    TimeCalibration? second = await QueryAsync(server, total.Token).ConfigureAwait(false);
                    if (second is { RttMs: >= 0 } b && b.RttMs < best.RttMs) best = b;
                }
                catch (OperationCanceledException)
                {
                }
                return best;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // 换下一个服务器。
            }
        }
        return null;
    }

    private static async Task<TimeCalibration?> QueryAsync(string server, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PerQueryTimeoutMs);

        IPAddress[] addresses = await Dns.GetHostAddressesAsync(server, timeout.Token).ConfigureAwait(false);
        IPAddress? address = null;
        foreach (var a in addresses)
        {
            if (a.AddressFamily == AddressFamily.InterNetwork) { address = a; break; }
        }
        if (address == null)
        {
            foreach (var a in addresses)
            {
                if (a.AddressFamily == AddressFamily.InterNetworkV6) { address = a; break; }
            }
        }
        if (address == null) return null;

        using var udp = new UdpClient(address.AddressFamily);
        var endpoint = new IPEndPoint(address, NtpPort);
        var request = new byte[48];
        request[0] = 0x1B;   // LI = 0, VN = 3, Mode = 3（客户端）

        double localSendMs = UnixMsNow();
        long sw0 = Stopwatch.GetTimestamp();
        await udp.SendAsync(request.AsMemory(), endpoint, timeout.Token).ConfigureAwait(false);
        UdpReceiveResult result = await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false);
        long sw1 = Stopwatch.GetTimestamp();

        double elapsedMs = (sw1 - sw0) * 1000.0 / Stopwatch.Frequency;
        double localReceiveMs = localSendMs + elapsedMs;
        (double OffsetMs, double RttMs)? sample =
            ParseServerSample(result.Buffer, result.Buffer.Length, localSendMs, localReceiveMs);
        if (sample == null) return null;
        return new TimeCalibration(server, sample.Value.OffsetMs, sample.Value.RttMs);
    }

    /// <summary>
    /// 读服务器回包里的 receive 与 transmit 时间戳，算本地时钟偏差与往返时间。
    /// 偏差 = 标准时间 - 本机时间。
    /// </summary>
    internal static (double OffsetMs, double RttMs)? ParseServerSample(
        byte[] packet, int length, double localSendMs, double localReceiveMs)
    {
        if (packet == null || length < 48 || packet.Length < 48) return null;
        int mode = packet[0] & 0x07;
        if (mode != 4) return null;           // 不是服务器回包
        if (packet[1] == 0) return null;      // stratum 0：未同步或 Kiss-o'-Death

        double serverReceiveMs = ReadNtpTimeMs(packet, 32);
        double serverTransmitMs = ReadNtpTimeMs(packet, 40);
        if (serverReceiveMs <= 0 || serverTransmitMs <= 0) return null;

        double offset = ((serverReceiveMs - localSendMs) + (serverTransmitMs - localReceiveMs)) / 2.0;
        double rtt = (localReceiveMs - localSendMs) - (serverTransmitMs - serverReceiveMs);
        if (double.IsNaN(offset) || double.IsInfinity(offset)) return null;
        if (rtt < -20 || rtt > 5000) return null;
        return (offset, Math.Max(0, rtt));
    }

    internal static double ReadNtpTimeMs(ReadOnlySpan<byte> packet, int offset)
    {
        uint seconds = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(offset, 4));
        uint fraction = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(offset + 4, 4));
        double unixSeconds = seconds - NtpEpochOffsetSeconds + fraction / 4_294_967_296.0;
        return unixSeconds * 1000.0;
    }

    internal static double OffsetMs(double t1, double t2, double t3, double t4)
        => ((t2 - t1) + (t3 - t4)) / 2.0;

    internal static double RttMs(double t1, double t2, double t3, double t4)
        => (t4 - t1) - (t3 - t2);

    private static double UnixMsNow()
    {
        long ticks = DateTimeOffset.UtcNow.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
        return ticks / (double)TimeSpan.TicksPerMillisecond;
    }
}
