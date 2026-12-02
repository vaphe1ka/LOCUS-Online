using System.Runtime.InteropServices;

namespace Locus.Server;

// Native systemd readiness. No notification outside a supervised process;
// failure to deliver a requested notification must not look like readiness.
internal static class ServiceNotify
{
    [DllImport("libsystemd.so.0",EntryPoint="sd_notify")]
    private static extern int Notify(int unsetEnvironment,[MarshalAs(UnmanagedType.LPUTF8Str)] string state);

    internal static void Ready()
    {
        if(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NOTIFY_SOCKET")))return;
        if(!OperatingSystem.IsLinux()||Notify(0,"READY=1")<=0)
            throw new InvalidOperationException("Service readiness notification failed.");
    }
}
