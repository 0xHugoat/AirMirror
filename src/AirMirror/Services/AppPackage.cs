using System;
using System.Runtime.InteropServices;
using System.Text;

namespace AirMirror.Services;

/// <summary>
/// Tells whether the application runs inside an MSIX package.
/// The package declares its own inbound firewall rules and a packaged process
/// cannot request elevation, so the in-app "Allow through Windows Firewall"
/// action has no purpose there.
/// </summary>
public static class AppPackage
{
    private const int AppModelErrorNoPackage = 15700;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref int packageFullNameLength,
        StringBuilder? packageFullName);

    public static bool IsPackaged
    {
        get
        {
            try
            {
                // A packaged process answers "buffer too small" instead of "no package".
                var length = 0;
                return GetCurrentPackageFullName(ref length, null) != AppModelErrorNoPackage;
            }
            catch
            {
                return false;
            }
        }
    }
}
