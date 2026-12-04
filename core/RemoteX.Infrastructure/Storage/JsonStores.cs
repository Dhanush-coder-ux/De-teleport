using System.Text.Json;
using Microsoft.Extensions.Options;
using RemoteX.Contracts.Storage;
using RemoteX.Domain.Entities;

namespace RemoteX.Infrastructure.Storage;

/// <summary>
/// Thread-safe, atomic JSON file persistence helper.
/// </summary>
public abstract class JsonFileStoreBase<T>
{
    private readonly string _filePath;
    private readonly JsonSerializerOptions _jsonOptions = RemoteXJsonDefaults.CreateOptions();

    protected JsonFileStoreBase(IOptions<StorageOptions> options, string fileName)
    {
        string dir = options.Value.DataDirectory;
        if (string.IsNullOrWhiteSpace(dir))
        {
            dir = StorageOptions.GetDefaultDataDirectory();
        }

        Directory.CreateDirectory(dir);
        _filePath = Path.Combine(dir, fileName);
    }

    protected async Task<T?> ReadCoreAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_filePath))
        {
            return default;
        }

        await using var stream = new FileStream(
            _filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 4096,
            useAsync: true);

        return await JsonSerializer.DeserializeAsync<T>(stream, _jsonOptions, cancellationToken).ConfigureAwait(false);
    }

    protected async Task WriteCoreAsync(T value, CancellationToken cancellationToken)
    {
        string? directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(
                tempPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true))
            {
                await JsonSerializer.SerializeAsync(stream, value, _jsonOptions, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(tempPath, _filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* best-effort cleanup */ }
            }
        }
    }
}

public sealed class JsonDeviceIdentityStore : JsonFileStoreBase<DeviceIdentity>, IDeviceIdentityStore
{
    public JsonDeviceIdentityStore(IOptions<StorageOptions> options)
        : base(options, "device-identity.json")
    {
    }

    public Task<DeviceIdentity?> LoadAsync(CancellationToken cancellationToken = default)
        => ReadCoreAsync(cancellationToken);

    public Task SaveAsync(DeviceIdentity identity, CancellationToken cancellationToken = default)
        => WriteCoreAsync(identity, cancellationToken);
}

public sealed class JsonSettingsStore : JsonFileStoreBase<AppSettings>, ISettingsStore
{
    public JsonSettingsStore(IOptions<StorageOptions> options)
        : base(options, "settings.json")
    {
    }

    public Task<AppSettings?> LoadAsync(CancellationToken cancellationToken = default)
        => ReadCoreAsync(cancellationToken);

    public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
        => WriteCoreAsync(settings, cancellationToken);
}

public sealed class JsonRecentSessionStore : JsonFileStoreBase<List<RecentSessionRecord>>, IRecentSessionStore
{
    public JsonRecentSessionStore(IOptions<StorageOptions> options)
        : base(options, "recent-sessions.json")
    {
    }

    public async Task<IReadOnlyList<RecentSessionRecord>> LoadAsync(CancellationToken cancellationToken = default)
        => (await ReadCoreAsync(cancellationToken).ConfigureAwait(false)) ?? [];

    public Task SaveAsync(IReadOnlyList<RecentSessionRecord> records, CancellationToken cancellationToken = default)
        => WriteCoreAsync(records.ToList(), cancellationToken);
}

public sealed class JsonKnownDeviceStore : JsonFileStoreBase<List<KnownDeviceRecord>>, IKnownDeviceStore
{
    public JsonKnownDeviceStore(IOptions<StorageOptions> options)
        : base(options, "known-devices.json")
    {
    }

    public async Task<IReadOnlyList<KnownDeviceRecord>> LoadAsync(CancellationToken cancellationToken = default)
        => (await ReadCoreAsync(cancellationToken).ConfigureAwait(false)) ?? [];

    public Task SaveAsync(IReadOnlyList<KnownDeviceRecord> devices, CancellationToken cancellationToken = default)
        => WriteCoreAsync(devices.ToList(), cancellationToken);
}
