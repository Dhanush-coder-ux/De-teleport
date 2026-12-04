using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;

namespace RemoteX.Core.Interop;

public sealed record NativeCandidateProbe(
    string Path,
    bool Exists,
    Machine? PeMachine,
    IReadOnlyList<string> ImportedDlls,
    IReadOnlyList<string> MissingDependencies,
    string? LoadError);

public sealed record NativePeInspection(
    bool IsValidPe,
    Machine? Machine,
    IReadOnlyList<string> ImportedDlls,
    string? InspectionError);

/// <summary>
/// Shared Windows native DLL resolver and PE dependency diagnostic helper for <c>RemoteX.Native.dll</c>.
/// Surfaces exact probed paths, PE architecture mismatches, and missing transitive dependencies instead of
/// failing with an opaque 0x8007007E error.
/// </summary>
public static class NativeLibraryLoader
{
    private static readonly ConcurrentDictionary<string, IntPtr> LoadedLibraries =
        new(StringComparer.OrdinalIgnoreCase);

    public static IntPtr Resolve(
        string libraryName,
        string expectedLibraryName,
        Assembly requestingAssembly,
        IReadOnlyList<string>? extraSearchDirectories = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedLibraryName);
        ArgumentNullException.ThrowIfNull(requestingAssembly);

        if (!string.Equals(libraryName, expectedLibraryName, StringComparison.Ordinal))
        {
            return IntPtr.Zero;
        }

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException($"{expectedLibraryName}.dll is only supported on Windows.");
        }

        string? assemblyDir = string.IsNullOrWhiteSpace(requestingAssembly.Location)
            ? null
            : Path.GetDirectoryName(requestingAssembly.Location);

        string cacheKey = $"{expectedLibraryName}|{AppContext.BaseDirectory}|{assemblyDir}";
        if (LoadedLibraries.TryGetValue(cacheKey, out IntPtr cached) && cached != IntPtr.Zero)
        {
            return cached;
        }

        IntPtr loaded = ProbeAndLoad(
            expectedLibraryName,
            AppContext.BaseDirectory,
            assemblyDir,
            RuntimeInformation.ProcessArchitecture,
            extraSearchDirectories);

        LoadedLibraries.TryAdd(cacheKey, loaded);
        return loaded;
    }

    /// <summary>
    /// Ensures the native library can be loaded and throws a detailed <see cref="DllNotFoundException"/> on failure.
    /// </summary>
    public static void EnsureLoaded(
        string baseLibraryName,
        Assembly requestingAssembly,
        IReadOnlyList<string>? extraSearchDirectories = null)
    {
        _ = Resolve(baseLibraryName, baseLibraryName, requestingAssembly, extraSearchDirectories);
    }

    public static IntPtr ProbeAndLoad(
        string baseLibraryName,
        string baseDirectory,
        string? assemblyDirectory,
        Architecture processArchitecture,
        IReadOnlyList<string>? extraSearchDirectories = null,
        bool probeDependenciesWithOs = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseLibraryName);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);

        IReadOnlyList<string> candidatePaths = BuildCandidatePaths(
            baseLibraryName,
            baseDirectory,
            assemblyDirectory,
            processArchitecture,
            extraSearchDirectories);

        var probes = new List<NativeCandidateProbe>(candidatePaths.Count);
        Exception? lastLoadException = null;

        foreach (string path in candidatePaths)
        {
            if (!File.Exists(path))
            {
                probes.Add(new NativeCandidateProbe(
                    path,
                    Exists: false,
                    PeMachine: null,
                    ImportedDlls: Array.Empty<string>(),
                    MissingDependencies: Array.Empty<string>(),
                    LoadError: "File not found."));
                continue;
            }

            try
            {
                IntPtr handle = NativeLibrary.Load(path);
                return handle;
            }
            catch (Exception ex)
            {
                lastLoadException = ex;
                NativePeInspection pe = InspectPe(path);
                IReadOnlyList<string> missingDeps = pe.IsValidPe && probeDependenciesWithOs
                    ? FindMissingDependencies(pe.ImportedDlls, Path.GetDirectoryName(path))
                    : Array.Empty<string>();

                string loadError = FormatLoadError(ex, pe, processArchitecture);
                probes.Add(new NativeCandidateProbe(
                    path,
                    Exists: true,
                    PeMachine: pe.Machine,
                    ImportedDlls: pe.ImportedDlls,
                    MissingDependencies: missingDeps,
                    LoadError: loadError));
            }
        }

        string message = BuildFailureMessage(baseLibraryName, processArchitecture, probes);
        throw new DllNotFoundException(message, lastLoadException);
    }

    public static IReadOnlyList<string> BuildCandidatePaths(
        string baseLibraryName,
        string baseDirectory,
        string? assemblyDirectory,
        Architecture processArchitecture,
        IReadOnlyList<string>? extraSearchDirectories = null)
    {
        string rid = processArchitecture switch
        {
            Architecture.X64 => "win-x64",
            Architecture.Arm64 => "win-arm64",
            Architecture.X86 => "win-x86",
            _ => "win-x64"
        };

        string fileName = baseLibraryName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? baseLibraryName
            : $"{baseLibraryName}.dll";

        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddRoot(string? root)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                return;
            }

            void AddPath(string p)
            {
                string full = Path.GetFullPath(p);
                if (seen.Add(full))
                {
                    paths.Add(full);
                }
            }

            AddPath(Path.Combine(root, fileName));
            AddPath(Path.Combine(root, "runtimes", rid, "native", fileName));
            if (!string.Equals(rid, "win-x64", StringComparison.OrdinalIgnoreCase))
            {
                AddPath(Path.Combine(root, "runtimes", "win-x64", "native", fileName));
            }
        }

        AddRoot(baseDirectory);
        AddRoot(assemblyDirectory);

        if (extraSearchDirectories is not null)
        {
            foreach (string extra in extraSearchDirectories)
            {
                AddRoot(extra);
            }
        }

        return paths;
    }

    public static NativePeInspection InspectPe(string dllPath)
    {
        try
        {
            using FileStream stream = File.OpenRead(dllPath);
            using var pe = new PEReader(stream);
            if (pe.PEHeaders.CoffHeader is null || pe.PEHeaders.PEHeader is null)
            {
                return new NativePeInspection(false, null, Array.Empty<string>(), "Missing PE/COFF headers.");
            }

            Machine machine = pe.PEHeaders.CoffHeader.Machine;
            List<string> imports = ReadImportTableDlls(pe);
            return new NativePeInspection(true, machine, imports, null);
        }
        catch (Exception ex)
        {
            return new NativePeInspection(false, null, Array.Empty<string>(), ex.Message);
        }
    }

    private static List<string> ReadImportTableDlls(PEReader pe)
    {
        var result = new List<string>();
        DirectoryEntry importDir = pe.PEHeaders.PEHeader!.ImportTableDirectory;
        if (importDir.RelativeVirtualAddress <= 0 || importDir.Size < 20)
        {
            return result;
        }

        PEMemoryBlock section = pe.GetSectionData(importDir.RelativeVirtualAddress);
        int maxBytes = Math.Min(importDir.Size, section.Length);
        ReadOnlySpan<byte> table = section.GetContent().AsSpan(0, maxBytes);

        for (int offset = 0; offset + 20 <= table.Length; offset += 20)
        {
            int originalFirstThunk = BitConverter.ToInt32(table.Slice(offset, 4));
            int nameRva = BitConverter.ToInt32(table.Slice(offset + 12, 4));
            int firstThunk = BitConverter.ToInt32(table.Slice(offset + 16, 4));

            if (originalFirstThunk == 0 && nameRva == 0 && firstThunk == 0)
            {
                break;
            }

            if (nameRva <= 0)
            {
                continue;
            }

            PEMemoryBlock nameBlock = pe.GetSectionData(nameRva);
            if (nameBlock.Length <= 0)
            {
                continue;
            }

            ReadOnlySpan<byte> nameBytes = nameBlock.GetContent().AsSpan();
            int nul = nameBytes.IndexOf((byte)0);
            if (nul > 0)
            {
                string dllName = Encoding.ASCII.GetString(nameBytes[..nul]);
                result.Add(dllName);
            }
        }

        return result;
    }

    private static IReadOnlyList<string> FindMissingDependencies(IReadOnlyList<string> importedDlls, string? localDir)
    {
        var missing = new List<string>();
        foreach (string dll in importedDlls)
        {
            if (IsWindowsApiSet(dll))
            {
                continue;
            }

            bool loaded = false;
            if (!string.IsNullOrWhiteSpace(localDir))
            {
                string localDep = Path.Combine(localDir, dll);
                if (File.Exists(localDep) && NativeLibrary.TryLoad(localDep, out IntPtr localHandle))
                {
                    NativeLibrary.Free(localHandle);
                    loaded = true;
                }
            }

            if (!loaded && NativeLibrary.TryLoad(dll, typeof(NativeLibraryLoader).Assembly, DllImportSearchPath.System32 | DllImportSearchPath.ApplicationDirectory, out IntPtr sysHandle))
            {
                NativeLibrary.Free(sysHandle);
                loaded = true;
            }

            if (!loaded)
            {
                missing.Add(dll);
            }
        }

        return missing;
    }

    private static bool IsWindowsApiSet(string dllName)
        => dllName.StartsWith("api-ms-win-", StringComparison.OrdinalIgnoreCase) ||
           dllName.StartsWith("ext-ms-win-", StringComparison.OrdinalIgnoreCase);

    private static Machine ExpectedMachine(Architecture architecture) => architecture switch
    {
        Architecture.X64 => Machine.Amd64,
        Architecture.Arm64 => Machine.Arm64,
        Architecture.X86 => Machine.I386,
        _ => Machine.Amd64
    };

    private static string FormatLoadError(Exception ex, NativePeInspection pe, Architecture processArchitecture)
    {
        if (!pe.IsValidPe)
        {
            return $"Invalid PE image ({pe.InspectionError ?? ex.Message})";
        }

        Machine expected = ExpectedMachine(processArchitecture);
        if (pe.Machine.HasValue && pe.Machine.Value != expected)
        {
            return $"Architecture mismatch: process is {processArchitecture} (expects {expected}), but DLL on disk is {pe.Machine.Value}.";
        }

        return $"{ex.GetType().Name}: {ex.Message}";
    }

    public static string BuildFailureMessage(
        string baseLibraryName,
        Architecture processArchitecture,
        IReadOnlyList<NativeCandidateProbe> candidates)
    {
        var sb = new StringBuilder();
        sb.Append($"Unable to load native library '{baseLibraryName}.dll' (ProcessArch={processArchitecture}, OS={RuntimeInformation.OSDescription}). ");

        var existingFailed = candidates.Where(c => c.Exists).ToList();
        if (existingFailed.Count == 0)
        {
            sb.Append("Native DLL was not found in any expected directory. Probed paths: ");
            sb.Append(string.Join("; ", candidates.Select(c => c.Path)));
            sb.Append(". Ensure RemoteX.Native.dll (x64) is deployed next to the executable or under runtimes/win-x64/native/.");
            return sb.ToString();
        }

        foreach (NativeCandidateProbe probe in existingFailed)
        {
            sb.Append($"Candidate '{probe.Path}' exists");
            if (probe.PeMachine.HasValue)
            {
                sb.Append($" [PE={probe.PeMachine.Value}]");
            }
            if (probe.MissingDependencies.Count > 0)
            {
                sb.Append($" -> Missing dependency DLL(s): {string.Join(", ", probe.MissingDependencies)}");
                if (probe.MissingDependencies.Any(d =>
                        d.Contains("MSVCP140", StringComparison.OrdinalIgnoreCase) ||
                        d.Contains("VCRUNTIME140", StringComparison.OrdinalIgnoreCase)))
                {
                    sb.Append(" (Install VC++ 2015-2022 Redistributable x64 or deploy statically linked RemoteX.Native.dll)");
                }
                if (probe.MissingDependencies.Any(d => d.Contains("MFPlat", StringComparison.OrdinalIgnoreCase)))
                {
                    sb.Append(" (Install Windows Media Feature Pack for MFPlat.dll)");
                }
            }
            if (!string.IsNullOrWhiteSpace(probe.LoadError))
            {
                sb.Append($" -> {probe.LoadError}");
            }
            sb.Append(". ");
        }

        return sb.ToString().Trim();
    }
}
