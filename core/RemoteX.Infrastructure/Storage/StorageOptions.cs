namespace RemoteX.Infrastructure.Storage;

/// <summary>
/// Configuration options for local persistence paths.
/// </summary>
public sealed class StorageOptions
{
    public const string SectionName = "RemoteX:Storage";

    /// <summary>
    /// Root local application data directory. Defaults to <c>%LOCALAPPDATA%/RemoteX</c>.
    /// </summary>
    public string DataDirectory { get; set; } = GetDefaultDataDirectory();

    public static string GetDefaultDataDirectory()
    {
        string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = AppContext.BaseDirectory;
        }

        return Path.Combine(baseDir, "RemoteX");
    }
}
