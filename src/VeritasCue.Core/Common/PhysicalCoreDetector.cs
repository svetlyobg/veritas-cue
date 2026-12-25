using System.Runtime.InteropServices;

namespace VeritasCue.Core.Common;

/// <summary>
/// Detects the number of physical CPU cores on the current machine (via Win32
/// <c>GetLogicalProcessorInformationEx</c> on Windows, falling back to
/// <see cref="Environment.ProcessorCount"/> / 2) and resolves the Whisper thread count
/// respecting any user-configured thread cap.
/// </summary>
public static class PhysicalCoreDetector
{
    private const int RelationProcessorCore = 0;
    private const int ErrorInsufficientBuffer = 122;

    private static readonly Lazy<int> CachedPhysicalCores = new(DetectPhysicalCoreCountCore);

    public static int DetectPhysicalCoreCount() => CachedPhysicalCores.Value;

    public static int ResolveWhisperThreads(int? maxThreadsCap, int? physicalCoreCountOverride = null)
    {
        int physical = physicalCoreCountOverride is > 0
            ? physicalCoreCountOverride.Value
            : DetectPhysicalCoreCount();

        if (maxThreadsCap is > 0)
        {
            return Math.Min(physical, maxThreadsCap.Value);
        }

        return physical;
    }

    private static int DetectPhysicalCoreCountCore()
    {
        if (OperatingSystem.IsWindows())
        {
            int? winCount = TryDetectWindowsPhysicalCores();
            if (winCount is > 0)
            {
                return winCount.Value;
            }
        }

        return Math.Max(1, Environment.ProcessorCount / 2);
    }

    private static int? TryDetectWindowsPhysicalCores()
    {
        try
        {
            uint length = 0;
            bool ok = GetLogicalProcessorInformationEx(RelationProcessorCore, IntPtr.Zero, ref length);
            if (!ok && Marshal.GetLastWin32Error() != ErrorInsufficientBuffer)
            {
                return null;
            }

            if (length == 0)
            {
                return null;
            }

            IntPtr buffer = Marshal.AllocHGlobal((int)length);
            try
            {
                if (!GetLogicalProcessorInformationEx(RelationProcessorCore, buffer, ref length))
                {
                    return null;
                }

                int coreCount = 0;
                int offset = 0;
                int total = (int)length;

                // SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX begins with:
                // int Relationship (offset 0), uint Size (offset 4)
                while (offset + 8 <= total)
                {
                    int relationship = Marshal.ReadInt32(buffer, offset);
                    int size = Marshal.ReadInt32(buffer, offset + 4);
                    if (size <= 0 || offset + size > total)
                    {
                        break;
                    }

                    if (relationship == RelationProcessorCore)
                    {
                        coreCount++;
                    }

                    offset += size;
                }

                return coreCount > 0 ? coreCount : null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(
        int relationshipType,
        IntPtr buffer,
        ref uint returnedLength);
}
