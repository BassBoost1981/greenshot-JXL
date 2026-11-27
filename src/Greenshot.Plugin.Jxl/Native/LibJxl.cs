/*
 * Greenshot - a free and open source screenshot tool
 * Copyright (C) 2007-2026 Thomas Braun, Jens Klingen, Robin Krom
 *
 * For more information see: https://getgreenshot.org/
 * The Greenshot project is hosted on GitHub https://github.com/greenshot/greenshot
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using log4net;

namespace Greenshot.Plugin.Jxl.Native;

/// <summary>
/// The part of the libjxl encoder API (jxl/encode.h, jxl/thread_parallel_runner.h of libjxl 0.12) Greenshot uses
/// </summary>
internal static class LibJxl
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(LibJxl));
    private const string JxlDll = "jxl.dll";
    private const string JxlThreadsDll = "jxl_threads.dll";
    // LOAD_LIBRARY_SEARCH_SYSTEM32: the libjxl DLLs are loaded one by one, their other imports (the Visual C++ runtime) only come from System32
    private const uint LoadLibrarySearchSystem32 = 0x00000800;

    /// <summary>
    /// The libjxl DLLs next to the plugin (Native\x64), each after the DLLs it depends on, with the SHA-256 of its image (see ComputeImageDigest).
    /// A DLL with another image isn't loaded. Update the digests together with the DLLs, JxlFileFormatHandlerTests checks they match.
    /// </summary>
    internal static readonly (string Dll, string Digest)[] NativeLibraries =
    {
        ("brotlicommon.dll", "b6a024f4a3d82dc80b8faad898ca4637fe6fc8e4e65042b6036d53a0d933bcb1"),
        ("brotlidec.dll", "6155edcd8dbb15e020d7f157074a9e3d4cec93d46d949192d23edcd37d1783d7"),
        ("brotlienc.dll", "02db3121417982f3cc4871fb487e2356a4ac233c1b9eafeaaacfc0341f5ccaa2"),
        ("jxl_cms.dll", "cf4d1e872fe0730b0a39d34cc8414fbf9a4c85424708c1552de270330ec8ae51"),
        (JxlThreadsDll, "2aa59fe1ed74715b7160b29c3ca4c3dc398212a0450d4b292c7174fa65305928"),
        (JxlDll, "b0a7f7721836359b29841cca0f15969e85bd386344f9ee0775292089bd3bcfda")
    };

    private static readonly Lazy<IntPtr> ThreadParallelRunner = new(LoadNativeLibraries);

    /// <summary>
    /// True when the libjxl DLLs next to the plugin passed the check and could be loaded: they are x64 only and need the Visual C++ runtime
    /// </summary>
    public static bool IsAvailable => ThreadParallelRunner.Value != IntPtr.Zero;

    /// <summary>
    /// The JxlThreadParallelRunner function, for JxlEncoderSetParallelRunner
    /// </summary>
    public static IntPtr ThreadParallelRunnerFunction => ThreadParallelRunner.Value;

    /// <summary>
    /// Check and load the DLLs with their full path, dependencies first, the DllImports below then use the loaded modules
    /// </summary>
    /// <returns>the address of JxlThreadParallelRunner, IntPtr.Zero if libjxl can't be used</returns>
    private static IntPtr LoadNativeLibraries()
    {
        if (!Environment.Is64BitProcess)
        {
            Log.Warn("libjxl is only available for 64-bit processes, JPEG XL can't be saved.");
            return IntPtr.Zero;
        }

        string directory = Path.GetDirectoryName(typeof(LibJxl).Assembly.Location) ?? string.Empty;
        IntPtr threadsModule = IntPtr.Zero;
        foreach (var (dll, digest) in NativeLibraries)
        {
            var dllPath = Path.Combine(directory, dll);
            IntPtr module;
            try
            {
                // Open for the check and keep it open until it is loaded, so the file can't be replaced in between
                using var file = new FileStream(dllPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var content = new byte[file.Length];
                int read = 0;
                while (read < content.Length)
                {
                    int count = file.Read(content, read, content.Length - read);
                    if (count == 0)
                    {
                        throw new EndOfStreamException();
                    }
                    read += count;
                }

                if (!string.Equals(ComputeImageDigest(content), digest, StringComparison.Ordinal))
                {
                    Log.WarnFormat("{0} isn't the libjxl file the JPEG XL plugin was built with, JPEG XL can't be saved.", dllPath);
                    return IntPtr.Zero;
                }

                module = LoadLibraryEx(dllPath, IntPtr.Zero, LoadLibrarySearchSystem32);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Log.WarnFormat("Couldn't check {0} ({1}), JPEG XL can't be saved.", dllPath, ex.Message);
                return IntPtr.Zero;
            }

            if (module == IntPtr.Zero)
            {
                Log.WarnFormat("Couldn't load {0} (error {1}), JPEG XL can't be saved.", dllPath, Marshal.GetLastWin32Error());
                return IntPtr.Zero;
            }

            if (dll == JxlThreadsDll)
            {
                threadsModule = module;
            }
        }

        var runner = GetProcAddress(threadsModule, "JxlThreadParallelRunner");
        if (runner == IntPtr.Zero)
        {
            Log.Warn("jxl_threads.dll has no JxlThreadParallelRunner, JPEG XL can't be saved.");
            return IntPtr.Zero;
        }

        uint version = JxlEncoderVersion();
        Log.InfoFormat("Using libjxl {0}.{1}.{2}", version / 1000000, version / 1000 % 1000, version % 1000);
        return runner;
    }

    /// <summary>
    /// The SHA-256 of a DLL up to the end of its last section, without the CheckSum field and the entry of the certificate table:
    /// what an Authenticode signature changes or appends. So it stays the same when the release build signs the DLL.
    /// For an unsigned DLL it is the SHA-256 of the file.
    /// </summary>
    /// <param name="file">The content of the DLL</param>
    /// <returns>The digest as lower case hex</returns>
    internal static string ComputeImageDigest(byte[] file)
    {
        if (file.Length < 0x40)
        {
            throw new InvalidDataException("Not a PE file");
        }
        int peHeader = BitConverter.ToInt32(file, 0x3C);
        if (peHeader < 0 || peHeader > file.Length - 24 || BitConverter.ToUInt32(file, peHeader) != 0x00004550)
        {
            throw new InvalidDataException("Not a PE file");
        }

        int coffHeader = peHeader + 4;
        int numberOfSections = BitConverter.ToUInt16(file, coffHeader + 2);
        int sizeOfOptionalHeader = BitConverter.ToUInt16(file, coffHeader + 16);
        int optionalHeader = coffHeader + 20;
        int sectionTable = optionalHeader + sizeOfOptionalHeader;
        if (sectionTable + (long)numberOfSections * 40 > file.Length)
        {
            throw new InvalidDataException("Truncated PE file");
        }
        bool pe32Plus = BitConverter.ToUInt16(file, optionalHeader) == 0x20B;
        int checkSum = optionalHeader + 64;
        // The certificate table is the fifth data directory
        int certificateTableEntry = optionalHeader + (pe32Plus ? 112 : 96) + 4 * 8;
        if (certificateTableEntry + 8 > sectionTable)
        {
            throw new InvalidDataException("Truncated PE header");
        }

        long end = 0;
        for (int i = 0; i < numberOfSections; i++)
        {
            int section = sectionTable + i * 40;
            end = Math.Max(end, BitConverter.ToUInt32(file, section + 20) + (long)BitConverter.ToUInt32(file, section + 16));
        }
        if (end > file.Length)
        {
            throw new InvalidDataException("Truncated PE file");
        }

        var image = (byte[])file.Clone();
        Array.Clear(image, checkSum, 4);
        Array.Clear(image, certificateTableEntry, 8);
        using var sha256 = SHA256.Create();
        return BitConverter.ToString(sha256.ComputeHash(image, 0, (int)end)).Replace("-", string.Empty).ToLowerInvariant();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string lpFileName, IntPtr hFile, uint dwFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true, BestFitMapping = false)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

    [DllImport(JxlDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint JxlEncoderVersion();

    [DllImport(JxlDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr JxlEncoderCreate(IntPtr memoryManager);

    [DllImport(JxlDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void JxlEncoderDestroy(IntPtr encoder);

    [DllImport(JxlDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern JxlEncoderStatus JxlEncoderSetParallelRunner(IntPtr encoder, IntPtr parallelRunner, IntPtr parallelRunnerOpaque);

    [DllImport(JxlDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void JxlEncoderInitBasicInfo(out JxlBasicInfo info);

    [DllImport(JxlDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern JxlEncoderStatus JxlEncoderSetBasicInfo(IntPtr encoder, ref JxlBasicInfo info);

    [DllImport(JxlDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void JxlColorEncodingSetToSRGB(out JxlColorEncoding colorEncoding, int isGray);

    [DllImport(JxlDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern JxlEncoderStatus JxlEncoderSetColorEncoding(IntPtr encoder, ref JxlColorEncoding colorEncoding);

    [DllImport(JxlDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr JxlEncoderFrameSettingsCreate(IntPtr encoder, IntPtr source);

    [DllImport(JxlDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern JxlEncoderStatus JxlEncoderSetFrameLossless(IntPtr frameSettings, int lossless);

    [DllImport(JxlDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern JxlEncoderStatus JxlEncoderSetFrameDistance(IntPtr frameSettings, float distance);

    [DllImport(JxlDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern float JxlEncoderDistanceFromQuality(float quality);

    [DllImport(JxlDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern JxlEncoderStatus JxlEncoderAddImageFrame(IntPtr frameSettings, ref JxlPixelFormat pixelFormat, IntPtr buffer, UIntPtr size);

    [DllImport(JxlDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void JxlEncoderCloseInput(IntPtr encoder);

    [DllImport(JxlDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern JxlEncoderStatus JxlEncoderProcessOutput(IntPtr encoder, ref IntPtr nextOut, ref UIntPtr availableOut);

    [DllImport(JxlDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int JxlEncoderGetError(IntPtr encoder);

    [DllImport(JxlThreadsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr JxlThreadParallelRunnerCreate(IntPtr memoryManager, UIntPtr numWorkerThreads);

    [DllImport(JxlThreadsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void JxlThreadParallelRunnerDestroy(IntPtr runner);

    [DllImport(JxlThreadsDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern UIntPtr JxlThreadParallelRunnerDefaultNumWorkerThreads();
}

internal enum JxlEncoderStatus
{
    Success = 0,
    Error = 1,
    NeedMoreOutput = 2,
}

/// <summary>
/// JxlBasicInfo, only the fields up to intrinsic_ysize are needed, Size covers the padding behind them
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 204)]
internal struct JxlBasicInfo
{
    public int HaveContainer;
    public uint XSize;
    public uint YSize;
    public uint BitsPerSample;
    public uint ExponentBitsPerSample;
    public float IntensityTarget;
    public float MinNits;
    public int RelativeToMaxDisplay;
    public float LinearBelow;
    public int UsesOriginalProfile;
    public int HavePreview;
    public int HaveAnimation;
    public int Orientation;
    public uint NumColorChannels;
    public uint NumExtraChannels;
    public uint AlphaBits;
    public uint AlphaExponentBits;
    public int AlphaPremultiplied;
    public uint PreviewXSize;
    public uint PreviewYSize;
    public uint AnimationTpsNumerator;
    public uint AnimationTpsDenominator;
    public uint AnimationNumLoops;
    public int AnimationHaveTimecodes;
    public uint IntrinsicXSize;
    public uint IntrinsicYSize;
}

/// <summary>
/// JxlColorEncoding, only filled by JxlColorEncodingSetToSRGB and handed back to libjxl
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 104)]
internal struct JxlColorEncoding
{
    public int ColorSpace;
}

internal enum JxlDataType
{
    UInt8 = 2,
}

[StructLayout(LayoutKind.Sequential)]
internal struct JxlPixelFormat
{
    public uint NumChannels;
    public JxlDataType DataType;
    public int Endianness;
    public UIntPtr Align;
}
