namespace PetrelRoute.Services;

public static class AppPaths
{
    public static string DataDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "PetrelRoute");

    public static string RulesFile => Path.Combine(DataDir, "rules.json");
    public static string StateFile => Path.Combine(DataDir, "state.json");
    public static string DomainCacheFile => Path.Combine(DataDir, "dnscache.json");
    public static string DnsBackupFile => Path.Combine(DataDir, "dns-backup.json");

    public static void Ensure()
    {
        Directory.CreateDirectory(DataDir);
    }
}
