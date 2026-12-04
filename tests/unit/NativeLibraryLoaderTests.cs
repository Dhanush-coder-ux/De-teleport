using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using RemoteX.Core.Interop;
using Xunit;

namespace RemoteX.UnitTests;

public sealed class NativeLibraryLoaderTests
{
    [Fact]
    public void BuildCandidatePaths_IncludesRootAndArchitectureNativeSubdirectories()
    {
        IReadOnlyList<string> paths = NativeLibraryLoader.BuildCandidatePaths(
            "RemoteX.Native",
            @"C:\Apps\RemoteX",
            @"C:\Libs\RemoteX",
            Architecture.X64,
            [@"C:\ExtraNative"]);

        Assert.Contains(@"C:\Apps\RemoteX\RemoteX.Native.dll", paths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(@"C:\Apps\RemoteX\runtimes\win-x64\native\RemoteX.Native.dll", paths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(@"C:\Libs\RemoteX\RemoteX.Native.dll", paths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(@"C:\ExtraNative\RemoteX.Native.dll", paths, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProbeAndLoad_WhenNativeDllIsMissing_ThrowsDllNotFoundWithProbedPaths()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"RemoteX_MissingDll_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var ex = Assert.Throws<DllNotFoundException>(() =>
                NativeLibraryLoader.ProbeAndLoad(
                    "RemoteX.Native",
                    tempDir,
                    assemblyDirectory: null,
                    Architecture.X64));

            Assert.Contains("RemoteX.Native.dll", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(tempDir, ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("runtimes", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ProbeAndLoad_WhenNativeDllIsCorrupt_ReportsInvalidPeImage()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"RemoteX_CorruptDll_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            string badDll = Path.Combine(tempDir, "RemoteX.Native.dll");
            File.WriteAllBytes(badDll, "NOT_A_VALID_PE_FILE"u8.ToArray());

            var ex = Assert.Throws<DllNotFoundException>(() =>
                NativeLibraryLoader.ProbeAndLoad(
                    "RemoteX.Native",
                    tempDir,
                    assemblyDirectory: null,
                    Architecture.X64,
                    probeDependenciesWithOs: false));

            Assert.Contains("Invalid PE image", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(badDll, ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ProbeAndLoad_WhenArchitectureMismatches_ReportsPeMachineMismatch()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"RemoteX_WrongArchDll_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            string x86Dll = Path.Combine(tempDir, "RemoteX.Native.dll");
            File.WriteAllBytes(x86Dll, BuildMinimalPeImage(Machine.I386, "KERNEL32.dll"));

            NativePeInspection pe = NativeLibraryLoader.InspectPe(x86Dll);
            Assert.True(pe.IsValidPe);
            Assert.Equal(Machine.I386, pe.Machine);

            var ex = Assert.Throws<DllNotFoundException>(() =>
                NativeLibraryLoader.ProbeAndLoad(
                    "RemoteX.Native",
                    tempDir,
                    assemblyDirectory: null,
                    Architecture.X64,
                    probeDependenciesWithOs: false));

            Assert.Contains("Architecture mismatch", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("I386", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void InspectPeAndProbeAndLoad_WhenTransitiveDependencyMissing_NamesExactMissingDll()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"RemoteX_MissingDep_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            const string missingDep = "RemoteX_Missing_Test_Dependency.dll";
            string dllPath = Path.Combine(tempDir, "RemoteX.Native.dll");
            File.WriteAllBytes(dllPath, BuildMinimalPeImage(Machine.Amd64, missingDep));

            NativePeInspection pe = NativeLibraryLoader.InspectPe(dllPath);
            Assert.True(pe.IsValidPe);
            Assert.Equal(Machine.Amd64, pe.Machine);
            Assert.Contains(missingDep, pe.ImportedDlls);

            var ex = Assert.Throws<DllNotFoundException>(() =>
                NativeLibraryLoader.ProbeAndLoad(
                    "RemoteX.Native",
                    tempDir,
                    assemblyDirectory: null,
                    Architecture.X64,
                    probeDependenciesWithOs: true));

            Assert.Contains(missingDep, ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Missing dependency DLL(s)", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void DeployedRemoteXNativeDll_IsX64_LoadsCleanly_AndHasNoDynamicMsvcRuntimeImports()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string deployedDll = Path.Combine(AppContext.BaseDirectory, "RemoteX.Native.dll");
        Assert.True(File.Exists(deployedDll), $"Expected deployed native DLL at {deployedDll}");

        NativePeInspection pe = NativeLibraryLoader.InspectPe(deployedDll);
        Assert.True(pe.IsValidPe, pe.InspectionError);
        Assert.Equal(Machine.Amd64, pe.Machine);

        // Must not require external MSVC runtime DLLs (statically linked with /MT)
        Assert.DoesNotContain(pe.ImportedDlls, d => d.Contains("MSVCP140", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(pe.ImportedDlls, d => d.Contains("VCRUNTIME140", StringComparison.OrdinalIgnoreCase));
        // MFPlat.DLL must be delay-loaded rather than a hard load-time import
        Assert.DoesNotContain(pe.ImportedDlls, d => d.Equals("MFPlat.DLL", StringComparison.OrdinalIgnoreCase));

        IntPtr handle = NativeLibraryLoader.ProbeAndLoad(
            "RemoteX.Native",
            AppContext.BaseDirectory,
            assemblyDirectory: null,
            RuntimeInformation.ProcessArchitecture);
        Assert.NotEqual(IntPtr.Zero, handle);
        NativeLibrary.Free(handle);
    }

    private static byte[] BuildMinimalPeImage(Machine machine, string importedDllName)
    {
        byte[] img = new byte[0x400];

        // DOS header
        img[0] = (byte)'M';
        img[1] = (byte)'Z';
        BitConverter.GetBytes(0x80).CopyTo(img, 0x3C);

        // PE signature "PE\0\0"
        img[0x80] = (byte)'P';
        img[0x81] = (byte)'E';

        // COFF header @ 0x84
        const int coff = 0x84;
        BitConverter.GetBytes((ushort)machine).CopyTo(img, coff + 0);
        BitConverter.GetBytes((ushort)1).CopyTo(img, coff + 2);    // NumberOfSections = 1
        BitConverter.GetBytes((ushort)0xF0).CopyTo(img, coff + 16); // SizeOfOptionalHeader = 240 (PE32+)
        BitConverter.GetBytes((ushort)0x2022).CopyTo(img, coff + 18); // Executable | LargeAddressAware | DLL

        // Optional Header (PE32+ magic 0x020B) @ 0x98
        const int opt = 0x98;
        BitConverter.GetBytes((ushort)0x020B).CopyTo(img, opt + 0);
        BitConverter.GetBytes(0x1000).CopyTo(img, opt + 32); // SectionAlignment
        BitConverter.GetBytes(0x200).CopyTo(img, opt + 36);  // FileAlignment
        BitConverter.GetBytes(0x3000).CopyTo(img, opt + 56); // SizeOfImage
        BitConverter.GetBytes(0x200).CopyTo(img, opt + 60);  // SizeOfHeaders
        BitConverter.GetBytes((ushort)2).CopyTo(img, opt + 68); // Subsystem: Windows GUI
        BitConverter.GetBytes(16).CopyTo(img, opt + 108);    // NumberOfRvaAndSizes

        // DataDirectory[1] = Import Table (opt + 112 + 8 = opt + 120)
        BitConverter.GetBytes(0x2000).CopyTo(img, opt + 120);
        BitConverter.GetBytes(40).CopyTo(img, opt + 124);

        // Section Header ".rdata" @ opt + 240 = 0x188
        const int sec = opt + 0xF0;
        Encoding.ASCII.GetBytes(".rdata").CopyTo(img, sec);
        BitConverter.GetBytes(0x100).CopyTo(img, sec + 8);   // VirtualSize
        BitConverter.GetBytes(0x2000).CopyTo(img, sec + 12); // VirtualAddress
        BitConverter.GetBytes(0x200).CopyTo(img, sec + 16);  // SizeOfRawData
        BitConverter.GetBytes(0x200).CopyTo(img, sec + 20);  // PointerToRawData
        BitConverter.GetBytes(0x40000040).CopyTo(img, sec + 36);

        // Import Descriptor @ 0x200 (VA 0x2000)
        BitConverter.GetBytes(0x2028).CopyTo(img, 0x200 + 12); // Name RVA
        BitConverter.GetBytes(0x2000).CopyTo(img, 0x200 + 16); // FirstThunk (non-zero)

        // Imported DLL ASCII string @ 0x228 (VA 0x2028)
        byte[] nameBytes = Encoding.ASCII.GetBytes(importedDllName);
        nameBytes.CopyTo(img, 0x228);

        return img;
    }
}
