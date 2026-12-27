using System.Runtime.InteropServices;
using System.Text;

namespace Ami.Probe;

internal static class ProbeVault {
    private static readonly object Gate = new();

    [DllImport("FixtureVault", EntryPoint = "probe_open")]
    public static extern int Create();

    [DllImport("FixtureVault", EntryPoint = "probe_read")]
    private static extern int Read(int slot, [Out] byte[] buffer);

    [DllImport("FixtureVault", EntryPoint = "probe_replace")]
    private static extern int Replace();

    [DllImport("FixtureVault", EntryPoint = "probe_lock")]
    private static extern int Lock();

    [DllImport("FixtureVault", EntryPoint = "probe_delete")]
    public static extern int Delete();

    public static bool Change(bool replace) {
        lock (Gate) {
            return (replace ? Replace() : Lock()) == 0;
        }
    }

    public static string? ReadFixture(int slot) {
        var buffer = new byte[36];
        lock (Gate) {
            int status = Read(slot, buffer);
            return status == 0 ? Encoding.ASCII.GetString(buffer) : null;
        }
    }
}
