using System.IO;

namespace RemoteX.Transfer.Files;

/// <summary>
/// Strict path and filename safety helpers for quarantined file transfer staging and destination resolution.
/// Rejects traversal, Alternate Data Streams, control characters, and Windows reserved device names.
/// </summary>
public static class SafeFilePathPolicy
{
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly HashSet<char> InvalidNameChars = Path.GetInvalidFileNameChars().ToHashSet();

    public static bool TrySanitizeFileName(string? rawName, out string sanitized)
    {
        sanitized = string.Empty;
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return false;
        }

        // Reject explicit traversal, separators, drive prefixes, ADS ':', or null/control bytes upfront
        foreach (char c in rawName)
        {
            if (c < 0x20 || c == ':' || c == '/' || c == '\\')
            {
                return false;
            }
        }

        if (rawName.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        string candidate = rawName.Trim().TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(candidate) || candidate is "." or "..")
        {
            return false;
        }

        var sb = new System.Text.StringBuilder(candidate.Length);
        foreach (char c in candidate)
        {
            sb.Append(InvalidNameChars.Contains(c) ? '_' : c);
        }

        string clean = sb.ToString().TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(clean))
        {
            return false;
        }

        string baseWithoutExt = Path.GetFileNameWithoutExtension(clean);
        if (ReservedDeviceNames.Contains(clean) || ReservedDeviceNames.Contains(baseWithoutExt))
        {
            return false;
        }

        if (clean.Length > 180)
        {
            string ext = Path.GetExtension(clean);
            if (ext.Length >= 40)
            {
                ext = ext[..40];
            }
            int keepStem = Math.Max(1, 180 - ext.Length);
            clean = clean[..keepStem] + ext;
        }

        sanitized = clean;
        return true;
    }

    public static string GetSessionStagingDirectory(string storageRoot, Guid sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageRoot);
        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException("Session ID must be non-empty.", nameof(sessionId));
        }

        string baseDir = Path.GetFullPath(Path.Combine(storageRoot, "TransferStaging"));
        string sessionDir = Path.GetFullPath(Path.Combine(baseDir, sessionId.ToString("N")));
        EnsureUnderRoot(baseDir, sessionDir);
        return sessionDir;
    }

    public static string GetStagingPartPath(string sessionStagingDir, Guid transferId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionStagingDir);
        if (transferId == Guid.Empty)
        {
            throw new ArgumentException("Transfer ID must be non-empty.", nameof(transferId));
        }

        string fullRoot = Path.GetFullPath(sessionStagingDir);
        string partPath = Path.GetFullPath(Path.Combine(fullRoot, $"{transferId:N}.part"));
        EnsureUnderRoot(fullRoot, partPath);
        return partPath;
    }

    public static string ResolveUniqueDestinationPath(string directoryPath, string sanitizedFileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        if (!TrySanitizeFileName(sanitizedFileName, out string safeName))
        {
            throw new ArgumentException("Filename failed safety validation.", nameof(sanitizedFileName));
        }

        string fullDir = Path.GetFullPath(directoryPath);
        string candidate = Path.GetFullPath(Path.Combine(fullDir, safeName));
        EnsureUnderRoot(fullDir, candidate);

        if (!File.Exists(candidate))
        {
            return candidate;
        }

        string stem = Path.GetFileNameWithoutExtension(safeName);
        string ext = Path.GetExtension(safeName);
        for (int i = 1; i <= 1000; i++)
        {
            string numbered = $"{stem} ({i}){ext}";
            string next = Path.GetFullPath(Path.Combine(fullDir, numbered));
            EnsureUnderRoot(fullDir, next);
            if (!File.Exists(next))
            {
                return next;
            }
        }

        throw new IOException("Could not allocate a unique filename in destination directory.");
    }

    private static void EnsureUnderRoot(string rootDir, string candidatePath)
    {
        string normalizedRoot = rootDir.EndsWith(Path.DirectorySeparatorChar)
            ? rootDir
            : rootDir + Path.DirectorySeparatorChar;
        if (!candidatePath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("Resolved file path escaped target root boundary.");
        }
    }
}
