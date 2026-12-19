namespace MidiKeyPlayer;

/// <summary>
/// 程序数据的落盘位置。默认在 %LOCALAPPDATA%\MidiKeyPlayer。
/// 测试与快照可以用 MIDIKEY_DATA_DIR 指到别的目录，避免写到用户的真实设置。
/// </summary>
internal static class AppPaths
{
    internal const string DataDirEnvVar = "MIDIKEY_DATA_DIR";

    internal static string DataDir
    {
        get
        {
            string over = (Environment.GetEnvironmentVariable(DataDirEnvVar) ?? "").Trim();
            if (over.Length > 0) return over;
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MidiKeyPlayer");
        }
    }
}
