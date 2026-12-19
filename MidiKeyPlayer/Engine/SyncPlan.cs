using System.Globalization;
using System.Text;

namespace MidiKeyPlayer.Engine;

/// <summary>
/// 定时同演的计划。不含网络状态，只是一段可以复制粘贴的文字。
/// 时间用 UTC 毫秒存储；地点用本地时间显示。
/// </summary>
internal sealed class SyncPlan
{
    internal const string Prefix = "mkps://";
    internal const string VersionTag = "v1";
    internal const int FingerprintLength = 16;

    internal const long MinAtUnixMs = 1_577_836_800_000;   // 2020-01-01
    internal const long MaxAtUnixMs = 4_102_444_800_000;   // 2100-01-01

    /// <summary>开始时刻（UTC 毫秒）。</summary>
    public long AtUnixMs { get; init; }

    /// <summary>起点（秒）。按未去开头空拍的原曲时间算。</summary>
    public double PositionSec { get; init; }

    /// <summary>速度倍数。</summary>
    public double Speed { get; init; } = 1.0;

    /// <summary>MIDI 文件字节的 SHA-256 前 16 位十六进制。</summary>
    public string Fingerprint { get; init; } = "";

    /// <summary>曲目总时长（秒）。0 表示未知。</summary>
    public double DurationSec { get; init; }

    /// <summary>声部数量。0 表示不校验。</summary>
    public int VoiceCount { get; init; }

    /// <summary>建议移调（半音）。每个人可以在待命后改自己的。</summary>
    public int Transpose { get; init; }

    public DateTimeOffset AtUtc => DateTimeOffset.FromUnixTimeMilliseconds(AtUnixMs);

    public DateTimeOffset AtLocal => AtUtc.ToLocalTime();

    public string Format()
    {
        var sb = new StringBuilder(140);
        sb.Append(Prefix).Append(VersionTag).Append('?');
        sb.Append("at=").Append(AtUnixMs.ToString(CultureInfo.InvariantCulture));
        sb.Append("&pos=").Append(Number(PositionSec));
        sb.Append("&rate=").Append(Number(Speed));
        sb.Append("&fp=").Append((Fingerprint ?? "").ToLowerInvariant());
        sb.Append("&dur=").Append(Number(DurationSec));
        sb.Append("&v=").Append(VoiceCount.ToString(CultureInfo.InvariantCulture));
        sb.Append("&x=").Append(Transpose.ToString(CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    private static string Number(double value)
        => value.ToString("0.###", CultureInfo.InvariantCulture);

    internal static bool TryParse(string? text, out SyncPlan? plan, out string error)
    {
        plan = null;
        error = "";

        string s = (text ?? "").Trim();
        if (s.Length == 0)
        {
            error = "同演串是空的。";
            return false;
        }

        // 允许从聊天记录里整段粘贴。从 mkps:// 开始取到第一个空白为止。
        int start = s.IndexOf(Prefix, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            error = "这段文字里没有同演串。同演串以 mkps:// 开头。";
            return false;
        }
        s = s[start..];
        int ws = s.IndexOfAny(new[] { ' ', '\t', '\r', '\n' });
        if (ws >= 0) s = s[..ws];

        s = s[Prefix.Length..];
        int q = s.IndexOf('?');
        if (q < 0)
        {
            error = "同演串里缺少参数。";
            return false;
        }

        string version = s[..q].Trim().TrimEnd('/');
        if (!version.Equals(VersionTag, StringComparison.OrdinalIgnoreCase))
        {
            error = $"同演串的版本不认识（{version}）。请用同一版本的程序。";
            return false;
        }

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string part in s[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0)
            {
                error = "同演串的格式不对。";
                return false;
            }
            fields[part[..eq]] = part[(eq + 1)..];
        }

        if (!fields.TryGetValue("at", out string? atText) ||
            !long.TryParse(atText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long at))
        {
            error = "同演串里缺少开始时间。";
            return false;
        }
        if (at < MinAtUnixMs || at > MaxAtUnixMs)
        {
            error = "同演串的开始时间不合法。";
            return false;
        }

        if (!fields.TryGetValue("pos", out string? posText))
        {
            error = "同演串里缺少起点。";
            return false;
        }
        if (!TryNumber(posText, out double pos) || pos < 0 || pos > 86_400)
        {
            error = "同演串的起点不合法。";
            return false;
        }

        double rate = 1.0;
        if (fields.TryGetValue("rate", out string? rateText))
        {
            if (!TryNumber(rateText, out rate) || rate < 0.1 || rate > 4.0)
            {
                error = "同演串的速度不合法。";
                return false;
            }
        }

        if (!fields.TryGetValue("fp", out string? fp) || !IsFingerprint(fp))
        {
            error = "同演串的曲目指纹不合法。";
            return false;
        }

        double dur = 0;
        if (fields.TryGetValue("dur", out string? durText))
        {
            if (!TryNumber(durText, out dur) || dur < 0 || dur > 86_400)
            {
                error = "同演串的曲目时长不合法。";
                return false;
            }
        }

        int voices = 0;
        if (fields.TryGetValue("v", out string? voicesText))
        {
            if (!int.TryParse(voicesText, NumberStyles.Integer, CultureInfo.InvariantCulture, out voices) ||
                voices < 0 || voices > 128)
            {
                error = "同演串的声部数不合法。";
                return false;
            }
        }

        int transpose = 0;
        if (fields.TryGetValue("x", out string? transposeText))
        {
            if (!int.TryParse(transposeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out transpose) ||
                transpose < -24 || transpose > 24)
            {
                error = "同演串的移调不合法。";
                return false;
            }
        }

        plan = new SyncPlan
        {
            AtUnixMs = at,
            PositionSec = pos,
            Speed = rate,
            Fingerprint = fp.ToLowerInvariant(),
            DurationSec = dur,
            VoiceCount = voices,
            Transpose = transpose,
        };
        return true;
    }

    private static bool TryNumber(string text, out double value)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
           && !double.IsNaN(value) && !double.IsInfinity(value);

    internal static bool IsFingerprint(string? text)
    {
        string s = text ?? "";
        if (s.Length != FingerprintLength) return false;
        foreach (char c in s)
        {
            bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!hex) return false;
        }
        return true;
    }
}
