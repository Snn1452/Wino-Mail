using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Wino.Platform.Windows.Services;

/// <summary>Finds a process belonging to an MSIX package family, not merely one with the same executable name.</summary>
public static class PackagedProcessLocator
{
    private const int ErrorInsufficientBuffer = 122;

    public static bool IsRunning(string processName, string packageFamilyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(processName);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageFamilyName);

        var processes = Process.GetProcessesByName(processName);
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    if (BelongsToPackageFamily(process, packageFamilyName))
                        return true;
                }
                catch (Win32Exception)
                {
                    // A process may exit between enumeration and inspection, or deny handle access.
                }
                catch (InvalidOperationException)
                {
                    // The process may exit between enumeration and inspection.
                }
            }

            return false;
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }
    }

    private static bool BelongsToPackageFamily(Process process, string packageFamilyName)
    {
        uint length = 0;
        var result = GetPackageFamilyName(process.Handle, ref length, null);
        if (result != ErrorInsufficientBuffer || length == 0)
            return false;

        var value = new StringBuilder(checked((int)length));
        result = GetPackageFamilyName(process.Handle, ref length, value);
        return result == 0 && string.Equals(value.ToString(), packageFamilyName, StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackageFamilyName(IntPtr process, ref uint packageFamilyNameLength, StringBuilder? packageFamilyName);
}
