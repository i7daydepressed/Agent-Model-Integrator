using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Ami.Configuration;

// два конца локального канала без имени в файловой системе и без слушающего порта
internal static class KeyTransport {
    private const string Descriptor = "AMI_KEYS_FD";
    public const int HeaderSize = 19;
    public const int Maximum = 8192;
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);

    public static Process Start(ProcessStartInfo info, out NetworkStream? stream) {
        stream = null;
        if (!OperatingSystem.IsMacOS()) {
            return Process.Start(info) ?? throw new IOException();
        }

        var pair = new int[2];
        if (socketpair(1, 1, 0, pair) != 0) {
            throw new IOException();
        }
        using var child = new SafeSocketHandle(pair[1], true);
        NetworkStream parent = Attach(pair[0]);
        try {
            info.Environment[Descriptor] = pair[1].ToString(CultureInfo.InvariantCulture);
            Process process = Process.Start(info) ?? throw new IOException();
            stream = parent;
            return process;
        } catch {
            parent.Dispose();
            throw;
        }
    }

    public static NetworkStream? Receive() {
        string? value = Environment.GetEnvironmentVariable(Descriptor);
        Environment.SetEnvironmentVariable(Descriptor, null);
        if (!OperatingSystem.IsMacOS() || !int.TryParse(value, NumberStyles.None,
                CultureInfo.InvariantCulture, out int fd) || fd < 3) {
            return null;
        }
        return Attach(fd);
    }

    private static NetworkStream Attach(int fd) {
        var handle = new SafeSocketHandle(fd, true);
        try {
            // в Darwin FIOCLEX без переменных аргументов. Проверяем FD_CLOEXEC через F_GETFD
            if (ioctl(fd, 0x20006601) != 0 || fcntl(fd, 1) != 1) {
                throw new IOException();
            }
            var socket = new Socket(handle);
            if (socket.AddressFamily != AddressFamily.Unix || socket.SocketType != SocketType.Stream || !socket.Connected) {
                socket.Dispose();
                throw new IOException();
            }
            return new NetworkStream(socket, ownsSocket: true) { WriteTimeout = 1000 };
        } catch {
            handle.Dispose();
            throw;
        }
    }

    [DllImport("libSystem")]
    private static extern int socketpair(int domain, int type, int protocol, [Out] int[] pair);

    [DllImport("libSystem")]
    private static extern int ioctl(int fd, nuint request);

    [DllImport("libSystem")]
    private static extern int fcntl(int fd, int action);
}
