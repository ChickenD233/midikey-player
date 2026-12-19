using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using MidiKeyPlayer.Engine;

namespace MidiKeyPlayer;

public partial class SettingsWindow
{
    private readonly ObservableCollection<SyncVoiceRow> _schedVoiceRows = new();

    private int _schedTranspose;

    private bool _schedUiUpdating;

    private void InitScheduleUi()
    {
        if (SchedVoiceList != null) SchedVoiceList.ItemsSource = _schedVoiceRows;

        SetSchedulePickers(RoundUpToFiveMinutes(DateTimeOffset.Now.AddMinutes(10)));

        var session = _mainWindow?.ScheduledSyncForSettings;
        if (session != null)
        {
            if (TxtSchedPlan != null) TxtSchedPlan.Text = session.Plan.Format();
            SetSchedulePickers(session.Plan.AtLocal);
            _schedTranspose = System.Math.Clamp(_mainWindow!.SyncTransposeForSettings, -24, 24);
            UpdateSchedTransposeText();
            RebuildSchedVoiceRows();
        }
        else
        {
            _schedTranspose = System.Math.Clamp(_mainWindow?.LocalTransposeForSettings ?? 0, -24, 24);
            UpdateSchedTransposeText();
        }

        _schedUiUpdating = true;
        if (SliderSchedTranspose != null) SliderSchedTranspose.Value = _schedTranspose;
        _schedUiUpdating = false;

        StartSyncUiTimer();
        RefreshSyncUi();
    }

    private static DateTimeOffset RoundUpToFiveMinutes(DateTimeOffset t)
    {
        var local = t.ToLocalTime();
        int rem = local.Minute % 5;
        if (rem != 0) local = local.AddMinutes(5 - rem);
        var bare = new DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute, 0,
            DateTimeKind.Unspecified);
        return new DateTimeOffset(bare, TimeZoneInfo.Local.GetUtcOffset(bare));
    }

    private void SetSchedulePickers(DateTimeOffset at)
    {
        var local = at.ToLocalTime();
        if (DtpSchedDate != null)
        {
            DtpSchedDate.SelectedDate = new DateTimeOffset(local.Year, local.Month, local.Day,
                0, 0, 0, TimeZoneInfo.Local.GetUtcOffset(local.DateTime));
        }
        if (TpSchedTime != null)
        {
            TpSchedTime.SelectedTime = new TimeSpan(local.Hour, local.Minute, 0);
        }
    }

    private bool TryReadScheduleTime(out DateTimeOffset at, out string error)
    {
        at = default;
        error = "";
        var date = DtpSchedDate?.SelectedDate;
        var time = TpSchedTime?.SelectedTime;
        if (date == null || time == null)
        {
            error = "先选开始日期与时间。";
            return false;
        }
        var d = date.Value;
        var local = new DateTime(d.Year, d.Month, d.Day, time.Value.Hours, time.Value.Minutes, 0,
            DateTimeKind.Unspecified);
        at = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
        return true;
    }

    private void UpdateSchedTransposeText()
    {
        if (TxtSchedTranspose != null)
            TxtSchedTranspose.Text = _schedTranspose > 0 ? $"+{_schedTranspose}" : _schedTranspose.ToString();
    }

    private void RebuildSchedVoiceRows()
    {
        if (_mainWindow == null) return;
        var old = new Dictionary<int, bool>();
        foreach (var r in _schedVoiceRows) old[r.Index] = r.IsMine;
        var mask = _mainWindow.SyncVoiceMask;
        var mine = mask != null ? new HashSet<int>(mask) : new HashSet<int>();
        int count = _mainWindow.SyncVoiceCountForSettings();

        _schedUiUpdating = true;
        _schedVoiceRows.Clear();
        for (int v = 0; v < count; v++)
        {
            string name = _mainWindow.SyncVoiceNameForSettings(v);
            bool on = old.TryGetValue(v, out bool was) ? was : mine.Contains(v);
            _schedVoiceRows.Add(new SyncVoiceRow
            {
                Index = v,
                Label = $"{v + 1}. {name}",
                IsMine = on,
                Tip = "只弹勾选的声部。每个人都选自己的声部。",
            });
        }
        _schedUiUpdating = false;
    }

    private List<int> CurrentSchedVoiceSelection()
    {
        var list = new List<int>();
        foreach (var row in _schedVoiceRows) if (row.IsMine) list.Add(row.Index);
        return list;
    }

    private void ApplySchedSelectionToMainWindow()
    {
        _mainWindow?.SetScheduledSyncVoicesForSettings(CurrentSchedVoiceSelection(), _schedTranspose);
    }

    private void RefreshScheduleUi()
    {
        var session = _mainWindow?.ScheduledSyncForSettings;
        bool has = session != null;
        bool editable = has && session!.State == SyncScheduleState.Armed;

        if (SchedArmedPanel != null) SchedArmedPanel.IsVisible = has;
        if (BtnSchedCancel != null)
            BtnSchedCancel.IsVisible = has && session!.State != SyncScheduleState.Due;
        if (BtnSchedGenerate != null) BtnSchedGenerate.IsEnabled = !has;
        if (BtnSchedJoin != null) BtnSchedJoin.IsEnabled = !has;
        if (TxtSchedInvite != null) TxtSchedInvite.IsEnabled = !has;
        if (DtpSchedDate != null) DtpSchedDate.IsEnabled = !has;
        if (TpSchedTime != null) TpSchedTime.IsEnabled = !has;
        if (SliderSchedTranspose != null) SliderSchedTranspose.IsEnabled = editable;
        if (SchedVoiceList != null) SchedVoiceList.IsEnabled = editable;
        if (BtnSchedCopy != null)
            BtnSchedCopy.IsEnabled = (TxtSchedPlan?.Text ?? "").Length > 0;

        if (!has)
        {
            if (TxtSchedStatus != null) TxtSchedStatus.Text = "";
            if (TxtSchedCalib != null) TxtSchedCalib.Text = "";
            if (TxtSchedWarn != null)
            {
                TxtSchedWarn.Text = (_mainWindow?.SyncTrackFingerprintForSettings() ?? "").Length == 0
                    ? "主界面还没载入 MIDI。先导入同一首曲子。"
                    : "";
            }
            return;
        }

        var plan = session!.Plan;
        string code = plan.Format();
        if (TxtSchedPlan != null && TxtSchedPlan.Text != code) TxtSchedPlan.Text = code;

        int voiceCount = _mainWindow?.SyncVoiceCountForSettings() ?? 0;
        if (_schedVoiceRows.Count != voiceCount) RebuildSchedVoiceRows();

        double remain = session.RemainingMs;
        string when = plan.AtLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        string state = session.State switch
        {
            SyncScheduleState.Calibrating => "正在校时…",
            SyncScheduleState.Due => "已到点，正在开始",
            SyncScheduleState.Failed => "出错了：" + session.Error,
            _ => $"还有 {FormatRemaining(remain)}",
        };
        if (TxtSchedStatus != null)
            TxtSchedStatus.Text = $"{when}（本地时间），{state}；起点 {plan.PositionSec:F1} 秒，速度 {plan.Speed * 100:F0}%";

        string calib;
        if (session.State == SyncScheduleState.Calibrating)
        {
            calib = "正在向网络标准时间对准本机时钟…";
        }
        else if (session.Calibrated)
        {
            calib = $"校时成功：{session.TimeServer}；本机时钟{DescribeOffset(session.OffsetMs)}，" +
                    $"往返 {session.RttMs:F0} 毫秒。";
        }
        else
        {
            calib = "校时失败，使用本机时钟。电脑时间不准会错拍，请检查网络。";
        }
        if (TxtSchedCalib != null) TxtSchedCalib.Text = calib;

        string warn;
        if (session.State == SyncScheduleState.Armed && (_mainWindow?.SyncVoiceMaskCountForSettings ?? 0) == 0)
            warn = "还没勾选声部。到点不会开始。请在上面勾选你要弹的声部。";
        else if (session.State == SyncScheduleState.Armed && remain <= 60_000)
            warn = "马上开始。请现在切到目标程序，并让它留在前台。";
        else if (session.State == SyncScheduleState.Armed)
            warn = "开始前请切到目标程序，并让本程序保持开着。到点会自动开始。";
        else
            warn = "";
        if (TxtSchedWarn != null) TxtSchedWarn.Text = warn;
    }

    private static string FormatRemaining(double ms)
    {
        long sec = (long)System.Math.Ceiling(System.Math.Max(0, ms) / 1000.0);
        if (sec >= 3600) return $"{sec / 3600} 小时 {(sec % 3600) / 60} 分";
        if (sec >= 60) return $"{sec / 60} 分 {sec % 60} 秒";
        return $"{sec} 秒";
    }

    private static string DescribeOffset(double offsetMs)
    {
        double a = System.Math.Abs(offsetMs);
        if (a < 0.5) return "与标准时间一致";
        string dir = offsetMs > 0 ? "比标准时间慢" : "比标准时间快";
        return a >= 1000 ? $"{dir} {a / 1000.0:F1} 秒" : $"{dir} {a:F0} 毫秒";
    }

    private void SaySched(string message)
    {
        if (TxtSchedHint != null) TxtSchedHint.Text = message;
        _mainWindow?.InsertSyncLogForSettings("定时同演：" + message);
    }

    private void SchedGenerate_Click(object? sender, RoutedEventArgs e)
    {
        if (_mainWindow == null) return;
        if (_mainWindow.SyncPlayingForSettings)
        {
            SaySched("正在播放。先停止，再设定时同演。");
            return;
        }
        if (_mainWindow.ScheduledSyncForSettings != null)
        {
            SaySched("已有待命的定时同演。先取消它，再设新的。");
            return;
        }
        if (!TryReadScheduleTime(out var at, out string timeError))
        {
            SaySched(timeError);
            return;
        }
        long atMs = at.ToUnixTimeMilliseconds();
        if (atMs <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 5000)
        {
            SaySched("开始时间要至少比现在晚 5 秒。");
            return;
        }
        if (_mainWindow.SyncTrackInfoForSettings() == null)
        {
            SaySched("主界面还没载入 MIDI。先导入一首，再生成同演串。");
            return;
        }
        double startPos = _mainWindow.SyncRawProgressSecondsForSettings();

        if (_sync != null) CloseSyncSession();

        _mainWindow.PrepareSyncTracksForSettings();
        var info = _mainWindow.SyncTrackInfoForSettings();
        if (info == null)
        {
            SaySched("主界面还没载入 MIDI。先导入一首，再生成同演串。");
            return;
        }

        var plan = new SyncPlan
        {
            AtUnixMs = atMs,
            PositionSec = startPos,
            Speed = System.Math.Clamp(
                System.Math.Round(_mainWindow.LocalSpeedForSettings * 20.0) / 20.0,
                PlaybackEngine.MinSpeed, PlaybackEngine.MaxSpeed),
            Fingerprint = info.Value.Fingerprint,
            DurationSec = info.Value.DurationSec,
            VoiceCount = _mainWindow.SyncVoiceCountForSettings(),
            Transpose = _mainWindow.LocalTransposeForSettings,
        };

        if (!_mainWindow.TryArmScheduledSyncForSettings(plan, out string error))
        {
            SaySched(error);
            return;
        }

        _schedTranspose = System.Math.Clamp(plan.Transpose, -24, 24);
        UpdateSchedTransposeText();
        SetSchedulePickers(plan.AtLocal);
        _schedUiUpdating = true;
        if (SliderSchedTranspose != null) SliderSchedTranspose.Value = _schedTranspose;
        _schedUiUpdating = false;
        RebuildSchedVoiceRows();
        ApplySchedSelectionToMainWindow();
        if (TxtSchedPlan != null) TxtSchedPlan.Text = plan.Format();
        SaySched("已生成并待命。把同演串发给朋友，再勾选你的声部。");
        RefreshSyncUi();
    }

    private void SchedJoin_Click(object? sender, RoutedEventArgs e)
    {
        if (_mainWindow == null) return;
        if (_mainWindow.SyncPlayingForSettings)
        {
            SaySched("正在播放。先停止，再加入定时同演。");
            return;
        }
        if (!SyncPlan.TryParse(TxtSchedInvite?.Text, out var plan, out string error) || plan == null)
        {
            SaySched(error);
            return;
        }
        if (_mainWindow.ScheduledSyncForSettings != null)
        {
            SaySched("已有待命的定时同演。先取消它，再加入新的。");
            return;
        }

        if (_sync != null) CloseSyncSession();

        if (!_mainWindow.TryArmScheduledSyncForSettings(plan, out error))
        {
            SaySched(error);
            return;
        }

        _schedTranspose = System.Math.Clamp(plan.Transpose, -24, 24);
        UpdateSchedTransposeText();
        SetSchedulePickers(plan.AtLocal);
        _schedUiUpdating = true;
        if (SliderSchedTranspose != null) SliderSchedTranspose.Value = _schedTranspose;
        _schedUiUpdating = false;
        RebuildSchedVoiceRows();
        ApplySchedSelectionToMainWindow();
        if (TxtSchedPlan != null) TxtSchedPlan.Text = plan.Format();
        SaySched("已加入并待命。记得勾选你的声部。");
        RefreshSyncUi();
    }

    private async void SchedCopy_Click(object? sender, RoutedEventArgs e)
    {
        string code = TxtSchedPlan?.Text ?? "";
        if (code.Length == 0)
        {
            SaySched("还没有同演串。先生成一条。");
            return;
        }
        bool ok = _mainWindow != null && await _mainWindow.CopyTextForSettingsAsync(this, code);
        if (TxtSchedHint != null) TxtSchedHint.Text = ok ? "已复制。发给朋友。" : "复制失败，请手动选中复制。";
    }

    private void SchedCancel_Click(object? sender, RoutedEventArgs e)
    {
        _mainWindow?.CancelScheduledSyncForSettings();
        RefreshSyncUi();
    }

    private void SchedVoiceToggle_Click(object? sender, RoutedEventArgs e)
    {
        if (_schedUiUpdating) return;
        ApplySchedSelectionToMainWindow();
        RefreshSyncUi();
    }

    private void SchedTranspose_Changed(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_schedUiUpdating) return;
        _schedTranspose = (int)System.Math.Round(SliderSchedTranspose?.Value ?? 0);
        UpdateSchedTransposeText();
        ApplySchedSelectionToMainWindow();
    }

    internal void FillSchedulePageForDev()
    {
        if (SyncConnectCard != null) SyncConnectCard.IsVisible = false;
        if (SyncRoomCard != null) SyncRoomCard.IsVisible = false;
        if (SyncIntroCard != null) SyncIntroCard.IsVisible = false;
        if (SyncScheduleCard != null) SyncScheduleCard.IsVisible = true;

        SetSchedulePickers(DateTimeOffset.Now.AddHours(2));
        if (TxtSchedPlan != null)
            TxtSchedPlan.Text = "mkps://v1?at=1790000000000&pos=12.5&rate=1&fp=3f2a91c4d8e05b76&dur=183.4&v=4&x=0";
        if (SchedArmedPanel != null) SchedArmedPanel.IsVisible = true;
        if (TxtSchedStatus != null)
            TxtSchedStatus.Text = $"{DateTime.Now.AddHours(2):yyyy-MM-dd HH:mm:ss}（本地时间），还有 1 小时 55 分";
        if (TxtSchedCalib != null)
            TxtSchedCalib.Text = "校时成功：ntp.aliyun.com；本机时钟比标准时间慢 12 毫秒，往返 30 毫秒。";
        if (TxtSchedWarn != null)
            TxtSchedWarn.Text = "开始前请切到目标程序，并让本程序保持开着。到点会自动开始。";
        if (TxtSchedHint != null) TxtSchedHint.Text = "已复制。发给朋友。";
        if (BtnSchedGenerate != null) BtnSchedGenerate.IsEnabled = false;
        if (BtnSchedJoin != null) BtnSchedJoin.IsEnabled = false;
        if (TxtSchedInvite != null) TxtSchedInvite.IsEnabled = false;
        if (BtnSchedCancel != null) BtnSchedCancel.IsVisible = true;
        if (BtnSchedCopy != null) BtnSchedCopy.IsEnabled = true;
        if (SchedVoiceList != null) SchedVoiceList.IsEnabled = true;
        if (SliderSchedTranspose != null) SliderSchedTranspose.IsEnabled = true;

        _schedUiUpdating = true;
        _schedVoiceRows.Clear();
        string[] names = { "主旋律", "和声", "贝斯", "鼓" };
        for (int v = 0; v < names.Length; v++)
        {
            _schedVoiceRows.Add(new SyncVoiceRow
            {
                Index = v,
                Label = $"{v + 1}. {names[v]}",
                IsMine = v == 0,
                Tip = "只弹勾选的声部。每个人都选自己的声部。",
            });
        }
        _schedTranspose = 0;
        if (SliderSchedTranspose != null) SliderSchedTranspose.Value = 0;
        UpdateSchedTransposeText();
        _schedUiUpdating = false;
    }

    internal void FillScheduleArmTestForDev()
    {
        if (SyncConnectCard != null) SyncConnectCard.IsVisible = false;
        if (SyncRoomCard != null) SyncRoomCard.IsVisible = false;
        if (SyncIntroCard != null) SyncIntroCard.IsVisible = false;
        if (SyncScheduleCard != null) SyncScheduleCard.IsVisible = true;

        SetSchedulePickers(RoundUpToFiveMinutes(DateTimeOffset.Now.AddMinutes(10)));
        SchedGenerate_Click(null, new RoutedEventArgs());

        var session = _mainWindow?.ScheduledSyncForSettings;
        if (session != null)
        {
            int waited = 0;
            while (session.State == SyncScheduleState.Calibrating && waited < 2500)
            {
                System.Threading.Thread.Sleep(50);
                waited += 50;
            }
            if (_schedVoiceRows.Count > 0)
            {
                _schedUiUpdating = true;
                _schedVoiceRows[0].IsMine = true;
                _schedUiUpdating = false;
                ApplySchedSelectionToMainWindow();
                RebuildSchedVoiceRows();
            }
        }
        RefreshSyncUi();
    }
}
