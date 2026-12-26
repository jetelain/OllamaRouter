using System.Runtime.InteropServices;

namespace OllamaRouter.App;

/// <summary>
/// Read-only Windows AC/battery power state probe. Never mutates any Windows power settings.
/// </summary>
public static class SystemPowerProbe
{
    private const byte AcLineStatusOffline = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    // DllImport with a blittable sequential struct keeps Native AOT compatibility without
    // requiring unsafe blocks in the project (matching WindowsProcessLauncher).
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus lpSystemPowerStatus);

    /// <summary>
    /// Returns <see langword="true"/> only when running on Windows,
    /// <c>GetSystemPowerStatus</c> succeeds, and <c>ACLineStatus == 0</c> (battery power).
    /// Returns <see langword="false"/> on non-Windows, failure, AC (<c>1</c>), or unknown (<c>255</c>).
    /// </summary>
    public static bool IsRunningOnBattery()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            return GetSystemPowerStatus(out var status) && status.ACLineStatus == AcLineStatusOffline;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        {
            return false;
        }
    }
}
