namespace MicLauncher.Models;

public sealed class AppSettings
{
    public string GameDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");

    public bool GameDirectoryConfigured { get; set; }
    public string JavaPath { get; set; } = "";
    public int MemoryMb { get; set; } = 4096;
    public int DownloadThreads { get; set; } = 12;
    public string DownloadSource { get; set; } = "Official";
    public string MsaClientId { get; set; } = "";
    public string MsaProfile { get; set; } = "mic";
    public string Accent { get; set; } = "Green";
    public string JvmArguments { get; set; } = "";
    public bool HideAfterLaunch { get; set; } = true;
    public bool ShowSnapshots { get; set; } = false;
    public string SelectedAccountId { get; set; } = "";
    public string SelectedVersionId { get; set; } = "";
    public Dictionary<string, DateTime> LastPlayed { get; set; } = new();
    public List<Account> Accounts { get; set; } = new();
    public List<string> FavoriteVersions { get; set; } = new();
    public Dictionary<string, List<string>> VersionResources { get; set; } = new();
    public string CurseForgeApiKey { get; set; } = "";
    public string Language { get; set; } = "zh-CN";
}
