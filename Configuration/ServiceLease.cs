using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Ami.Configuration;

internal sealed class ServiceLease : IDisposable {
    private const string LibSystem = "/usr/lib/libSystem.B.dylib";
    private const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode DirectoryMode = PrivateFileMode | UnixFileMode.UserExecute;

    // открываем без ожидания для FIFO, без наследования после exec и перехода по ссылкам
    // https://github.com/apple-oss-distributions/xnu/blob/f6217f891ac0bb64f3d375211650a4c1ff8ca1ea/bsd/sys/fcntl.h#L115-L182
    private const int OpenFlags = 0x00000004 | 0x01000000 | 0x20000000;
    private const int OpenDirectory = 0x00100000;
    private const int NotFound = 2;
    private const int AlreadyExists = 17;
    private const int WouldBlock = 35;

    private readonly SafeFileHandle folder;
    private SafeFileHandle? lockFile;

    private ServiceLease(SafeFileHandle folder) {
        this.folder = folder;
    }

    public static ServiceLease? TryAcquire(string directory) {
        if (!OperatingSystem.IsMacOS()) {
            throw new PlatformNotSupportedException();
        }
        if (!Path.IsPathFullyQualified(directory) || directory.Contains('\0') || directory == "/" ||
            Path.GetFullPath(directory) != directory || GetEffectiveUserId() == 0) {
            throw new InvalidDataException();
        }
        directory = Path.TrimEndingDirectorySeparator(directory);
        string name = Path.GetFileName(directory);
        // создаем только последний каталог относительно проверенного пути
        // https://github.com/apple-oss-distributions/xnu/blob/f6217f891ac0bb64f3d375211650a4c1ff8ca1ea/bsd/vfs/vfs_syscalls.c#L10445-L10463
        using SafeFileHandle parent = Open(Path.GetDirectoryName(directory)!, OpenFlags | OpenDirectory);
        if (parent.IsInvalid) {
            throw new IOException();
        }
        if (MakeDirectoryAt(parent, name, (ushort)DirectoryMode) != 0 && Marshal.GetLastPInvokeError() != AlreadyExists) {
            throw new IOException();
        }

        var lease = new ServiceLease(OpenAt(parent, name, OpenFlags | OpenDirectory));
        bool acquired = false;
        try {
            // замена файла lock не должна позволить второй запуск в том же каталоге
            RequirePrivate(lease.folder, DirectoryMode);
            if (!TryLock(lease.folder)) {
                return null;
            }

            using SafeFileHandle route = OpenAt(lease.folder, "route", OpenFlags);
            if (!route.IsInvalid || Marshal.GetLastPInvokeError() != NotFound) {
                RequirePrivate(route, PrivateFileMode, allowReadOnly: true);
            }

            using SafeFileHandle connections = OpenAt(lease.folder, "connections.json", OpenFlags);
            if (!connections.IsInvalid || Marshal.GetLastPInvokeError() != NotFound) {
                RequirePrivate(connections, PrivateFileMode);
            }

            lease.lockFile = OpenAt(lease.folder, "lock", OpenFlags);
            if (lease.lockFile.IsInvalid && Marshal.GetLastPInvokeError() == NotFound) {
                lease.lockFile.Dispose();
                var options = new FileStreamOptions {
                    Access = FileAccess.Write,
                    Mode = FileMode.CreateNew,
                    UnixCreateMode = PrivateFileMode
                };
                // создаем пустой файл без перезаписи, затем проверяем его относительно каталога
                // https://github.com/dotnet/runtime/blob/e90aefe1c96f1632dd6892fb72fc179ef60d64a6/src/libraries/System.Private.CoreLib/src/System/IO/FileStream.cs#L182-L216
                using (new FileStream(Path.Combine(directory, "lock"), options)) { }
                lease.lockFile = OpenAt(lease.folder, "lock", OpenFlags);
            }
            RequirePrivate(lease.lockFile, PrivateFileMode);
            acquired = TryLock(lease.lockFile);
            return acquired ? lease : null;
        } finally {
            if (!acquired) {
                lease.Dispose();
            }
        }
    }

    private static void RequirePrivate(SafeFileHandle handle, UnixFileMode expected, bool allowReadOnly = false) {
        bool directory = expected == DirectoryMode;
        // fgetattrlist возвращает длину, тип, UID, режим, смещение и длину ACL, для файла еще число ссылок
        // https://github.com/apple-oss-distributions/xnu/blob/f6217f891ac0bb64f3d375211650a4c1ff8ca1ea/bsd/sys/attr.h#L416-L543
        // https://github.com/apple-oss-distributions/xnu/blob/f6217f891ac0bb64f3d375211650a4c1ff8ca1ea/bsd/vfs/vfs_attrlist.c#L3486-L3524
        const uint typeOwnerModeAndAcl = 0x8 | 0x8000 | 0x20000 | 0x400000;
        uint[] attributes = [5, typeOwnerModeAndAcl, 0, 0, directory ? 0u : 1u, 0];
        uint[] values = new uint[directory ? 6 : 7];
        uint size = (uint)values.Length * sizeof(uint);
        if (handle.IsInvalid || GetAttributes(handle, attributes, values, size, 0) != 0 ||
            values[0] != size || values[1] != (directory ? 2 : 1) || values[2] != GetEffectiveUserId() ||
            values[5] != 0 || (!directory && values[6] != 1)) {
            throw new InvalidDataException();
        }
        var mode = (UnixFileMode)(values[3] & 0xfff);
        if (mode != expected && !(allowReadOnly && mode == UnixFileMode.UserRead)) {
            throw new InvalidDataException();
        }
    }

    private static bool TryLock(SafeFileHandle handle) {
        // LOCK_EX | LOCK_NB, ядро освобождает блокировку при закрытии последнего дескриптора
        // https://github.com/apple-oss-distributions/xnu/blob/f6217f891ac0bb64f3d375211650a4c1ff8ca1ea/bsd/kern/kern_descrip.c#L5807-L5856
        if (Flock(handle, 2 | 4) == 0) {
            return true;
        }
        if (Marshal.GetLastPInvokeError() == WouldBlock) {
            return false;
        }
        throw new IOException();
    }

    public void Dispose() {
        lockFile?.Dispose();
        folder.Dispose();
    }

    [DllImport(LibSystem, EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    [DllImport(LibSystem, EntryPoint = "open", SetLastError = true)]
    private static extern SafeFileHandle Open(string path, int flags);

    [DllImport(LibSystem, EntryPoint = "openat", SetLastError = true)]
    private static extern SafeFileHandle OpenAt(SafeFileHandle parent, string name, int flags);

    [DllImport(LibSystem, EntryPoint = "mkdirat", SetLastError = true)]
    private static extern int MakeDirectoryAt(SafeFileHandle parent, string name, ushort mode);

    [DllImport(LibSystem, EntryPoint = "fgetattrlist", SetLastError = true)]
    private static extern int GetAttributes(
        SafeFileHandle handle,
        uint[] attributes,
        [Out] uint[] values,
        nuint size,
        nuint options);

    [DllImport(LibSystem, EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(SafeFileHandle handle, int flags);
}
