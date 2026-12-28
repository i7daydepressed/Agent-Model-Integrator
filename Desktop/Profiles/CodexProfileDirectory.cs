using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Ami.Codex;

internal sealed class CodexProfileDirectory : IDisposable {
    private const string LibSystem = "/usr/lib/libSystem.B.dylib";
    private const int ReadFlags = 0x00000004 | 0x01000000 | 0x20000000;
    private const int DirectoryFlag = 0x00100000;
    private const int CreateFlags = ReadFlags | 0x00000002 | 0x00000200 | 0x00000800;
    private const int NotFound = 2;
    private const int Exists = 17;
    private const int RenameSwap = 0x00000002;
    private const int RenameExclusive = 0x00000004;
    private const int RemoveDirectory = 0x00000080;
    private const int MaxBytes = 8 * 1024 * 1024;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;
    private const UnixFileMode UnsafeWrite = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite |
        UnixFileMode.SetUser | UnixFileMode.SetGroup | UnixFileMode.StickyBit;

    private readonly SafeFileHandle parent;
    private readonly string absolute;
    private readonly string leaf;
    private SafeFileHandle? directory;

    public CodexFileIdentity ParentIdentity { get; }
    public CodexFileIdentity? Identity => directory is null ? null : Metadata(directory, true);
    public bool ExistsOnDisk => directory is not null;

    private CodexProfileDirectory(string absolute, SafeFileHandle parent, SafeFileHandle? directory) {
        this.absolute = absolute;
        this.parent = parent;
        this.directory = directory;
        leaf = Path.GetFileName(absolute);
        ParentIdentity = Metadata(parent, true, parentDirectory: true);
        if (directory is not null) {
            _ = Metadata(directory, true);
        }
    }

    public static CodexProfileDirectory Open(string home) {
        if (!OperatingSystem.IsMacOS() || GetEffectiveUserId() == 0) {
            throw new CodexProfileFailure("unsupported");
        }

        string path = Normalize(home);
        SafeFileHandle parent = OpenAbsolute(Path.GetDirectoryName(path)!, ReadFlags | DirectoryFlag);
        if (parent.IsInvalid) {
            parent.Dispose();
            throw new CodexProfileFailure("unsafe_path");
        }

        SafeFileHandle? folder = null;
        try {
            folder = OpenAt(parent, Path.GetFileName(path), ReadFlags | DirectoryFlag);
            if (folder.IsInvalid) {
                int error = Marshal.GetLastPInvokeError();
                folder.Dispose();
                folder = null;
                if (error != NotFound) {
                    throw new CodexProfileFailure("unsafe_path");
                }
            }

            return new(path, parent, folder);
        } catch {
            folder?.Dispose();
            parent.Dispose();
            throw;
        }
    }

    private static string Normalize(string home) {
        if (string.IsNullOrEmpty(home) || home.Contains('\0') || !Path.IsPathFullyQualified(home)) {
            throw new CodexProfileFailure("unsafe_path");
        }

        string path = Path.TrimEndingDirectorySeparator(home);
        if (path == "/" || Path.GetFullPath(path) != path) {
            throw new CodexProfileFailure("unsafe_path");
        }

        // штатные системные псевдонимы macOS, дальнейшие ссылки запрещены
        if (path.StartsWith("/tmp/", StringComparison.Ordinal) || path.StartsWith("/var/", StringComparison.Ordinal)) {
            path = "/private" + path;
        }

        return path;
    }

    public void Create() {
        if (directory is not null) {
            return;
        }

        if (!StillCurrent() || !OwnedWritableParent()) {
            throw new CodexProfileFailure("stale_plan");
        }

        if (MakeDirectoryAt(parent, leaf, (uint)PrivateDirectory) != 0) {
            throw new CodexProfileFailure(Marshal.GetLastPInvokeError() == Exists ? "stale_plan" : "write_failed");
        }

        directory = OpenAt(parent, leaf, ReadFlags | DirectoryFlag);
        CodexFileIdentity identity = Metadata(directory, true);
        if (identity.Mode != PrivateDirectory) {
            throw new CodexProfileFailure("unsafe_path");
        }
    }

    public void RemoveEmptyCreatedDirectory() {
        if (directory is not null && StillCurrent()) {
            // удаление непустого каталога ядро отклоняет
            UnlinkAt(parent, leaf, RemoveDirectory);
        }
    }

    public void Lock() {
        if (directory is null || Flock(directory, 2 | 4) != 0) {
            throw new CodexProfileFailure("stale_plan");
        }
    }

    public bool StillCurrent() {
        try {
            using CodexProfileDirectory opened = Open(absolute);
            return opened.ParentIdentity == ParentIdentity && opened.Identity == Identity;
        } catch (CodexProfileFailure) {
            return false;
        }
    }

    public CodexProfileFile? Read(string name) {
        if (directory is null) {
            return null;
        }

        using SafeFileHandle handle = OpenAt(directory, name, ReadFlags);
        if (handle.IsInvalid) {
            if (Marshal.GetLastPInvokeError() == NotFound) {
                return null;
            }

            throw new CodexProfileFailure("unsafe_path");
        }

        CodexFileIdentity identity = Metadata(handle, false);
        using var stream = new FileStream(handle, FileAccess.Read);
        long length = stream.Length;
        if (length < 0 || length > MaxBytes) {
            throw new CodexProfileFailure("invalid_profile");
        }

        byte[] bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1 || Metadata(handle, false) != identity || stream.Length != length) {
            throw new CodexProfileFailure("stale_plan");
        }

        return new(identity, bytes);
    }

    public void Install(string name, CodexProfileFile? original, byte[] content, Func<bool> preflight) {
        if (directory is null || (original is not null && (original.Identity.Mode & UnixFileMode.UserWrite) == 0) ||
            (Metadata(directory, true).Mode & PrivateDirectory) != PrivateDirectory) {
            throw new CodexProfileFailure("write_failed");
        }

        string stage = ".ami-stage-" + Guid.NewGuid().ToString("N");
        string? backup = original is null ? null : name + ".before-ami." + Guid.NewGuid().ToString("N");
        bool stageCreated = false;
        bool backupCreated = false;
        bool keepStage = false;
        bool keepBackup = false;
        try {
            CreatePrivate(stage, content, out stageCreated);
            CodexProfileFile staged = Read(stage) ?? throw new CodexProfileFailure("write_failed");
            if (!staged.Bytes.AsSpan().SequenceEqual(content)) {
                throw new CodexProfileFailure("stale_plan");
            }

            if (backup is not null && original is not null) {
                CreatePrivate(backup, original.Bytes, out backupCreated);
                CodexProfileFile saved = Read(backup) ?? throw new CodexProfileFailure("write_failed");
                if (!saved.Bytes.AsSpan().SequenceEqual(original.Bytes)) {
                    throw new CodexProfileFailure("stale_plan");
                }
            }

            if (!CheckPreflight(preflight) || !CodexProfileFile.Equal(Read(name), original)) {
                throw new CodexProfileFailure("stale_plan");
            }

            if (original is null) {
                if (RenameAt(directory, stage, directory, name, RenameExclusive) != 0) {
                    throw new CodexProfileFailure(Marshal.GetLastPInvokeError() == Exists ? "stale_plan" : "write_failed");
                }

                stageCreated = false;
                if (!CheckPreflight(preflight) || !Matches(name, staged)) {
                    if (Matches(name, staged) && RenameAt(directory, name, directory, stage, RenameExclusive) == 0) {
                        stageCreated = true;
                        throw new CodexProfileFailure("stale_plan");
                    }

                    throw new CodexProfileFailure("recovery_required");
                }

                return;
            }

            if (RenameAt(directory, stage, directory, name, RenameSwap) != 0) {
                throw new CodexProfileFailure("write_failed");
            }

            // сохраняем обе версии, пока обмен не подтвержден
            keepStage = true;
            keepBackup = true;
            if (!Matches(name, staged) || !Matches(stage, original) || !CheckPreflight(preflight)) {
                if (Matches(name, staged) && RenameAt(directory, stage, directory, name, RenameSwap) == 0) {
                    keepStage = false;
                    keepBackup = false;
                    throw new CodexProfileFailure("stale_plan");
                }

                throw new CodexProfileFailure("recovery_required");
            }

            if (UnlinkAt(directory, stage, 0) != 0) {
                throw new CodexProfileFailure("recovery_required");
            }
            stageCreated = false;
        } finally {
            if (stageCreated && !keepStage) {
                UnlinkAt(directory, stage, 0);
            }
            if (backup is not null && backupCreated && !keepBackup) {
                UnlinkAt(directory, backup, 0);
            }
        }
    }

    private bool Matches(string name, CodexProfileFile expected) {
        try {
            return expected.SameAs(Read(name));
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or CodexProfileFailure) {
            return false;
        }
    }

    private static bool CheckPreflight(Func<bool> preflight) {
        try {
            return preflight();
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or CodexProfileFailure) {
            return false;
        }
    }

    private void CreatePrivate(string name, byte[] bytes, out bool created) {
        created = false;
        using SafeFileHandle handle = CreateAt(directory!, name, CreateFlags, (uint)PrivateFile);
        if (handle.IsInvalid) {
            throw new CodexProfileFailure("write_failed");
        }

        created = true;
        if (ChangeMode(handle, (uint)PrivateFile) != 0 || Metadata(handle, false).Mode != PrivateFile) {
            throw new CodexProfileFailure("unsafe_path");
        }

        using var stream = new FileStream(handle, FileAccess.Write);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    private bool OwnedWritableParent() {
        return ParentIdentity.Owner == GetEffectiveUserId() &&
            (ParentIdentity.Mode & PrivateDirectory) == PrivateDirectory && (ParentIdentity.Mode & UnsafeWrite) == 0;
    }

    private static CodexFileIdentity Metadata(SafeFileHandle handle, bool isDirectory, bool parentDirectory = false) {
        // длина, устройство, тип, владелец, режим, ACL, идентификатор файла и число ссылок
        // https://github.com/apple-oss-distributions/xnu/blob/f6217f891ac0bb64f3d375211650a4c1ff8ca1ea/bsd/sys/attr.h#L410-L543
        uint common = 0x2 | 0x8 | 0x8000 | 0x20000 | 0x02000000;
        if (!parentDirectory) {
            common |= 0x400000;
        }
        uint[] attributes = [5, common, 0, 0, isDirectory ? 0u : 1u, 0];
        uint[] values = new uint[parentDirectory ? 7 : isDirectory ? 9 : 10];
        uint size = (uint)values.Length * sizeof(uint);

        if (handle.IsInvalid || GetAttributes(handle, attributes, values, size, 0) != 0 ||
            values[0] != size || values[2] != (isDirectory ? 2u : 1u)) {
            throw new CodexProfileFailure("unsafe_path");
        }

        var mode = (UnixFileMode)(values[4] & 0xfff);
        if (!parentDirectory) {
            if (values[3] != GetEffectiveUserId() || values[6] != 0 || (mode & UnsafeWrite) != 0 ||
                (!isDirectory && (values[9] != 1 || (mode & UnixFileMode.UserRead) == 0 ||
                    (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0))) {
                throw new CodexProfileFailure("unsafe_path");
            }
        }

        int idIndex = parentDirectory ? 5 : 7;
        ulong id = values[idIndex] | ((ulong)values[idIndex + 1] << 32);
        if (id == 0) {
            throw new CodexProfileFailure("unsafe_path");
        }
        return new(values[1], id, values[3], mode);
    }

    public void Dispose() {
        directory?.Dispose();
        parent.Dispose();
    }

    [DllImport(LibSystem, EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    [DllImport(LibSystem, EntryPoint = "open", SetLastError = true)]
    private static extern SafeFileHandle OpenAbsolute(string path, int flags);

    [DllImport(LibSystem, EntryPoint = "openat", SetLastError = true)]
    private static extern SafeFileHandle OpenAt(SafeFileHandle folder, string name, int flags);

    [DllImport(LibSystem, EntryPoint = "openat", SetLastError = true)]
    private static extern SafeFileHandle CreateAt(SafeFileHandle folder, string name, int flags, uint mode);

    [DllImport(LibSystem, EntryPoint = "mkdirat", SetLastError = true)]
    private static extern int MakeDirectoryAt(SafeFileHandle folder, string name, uint mode);

    [DllImport(LibSystem, EntryPoint = "fchmod", SetLastError = true)]
    private static extern int ChangeMode(SafeFileHandle file, uint mode);

    [DllImport(LibSystem, EntryPoint = "fgetattrlist", SetLastError = true)]
    private static extern int GetAttributes(SafeFileHandle handle, uint[] attributes, [Out] uint[] values, nuint size, nuint options);

    [DllImport(LibSystem, EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(SafeFileHandle handle, int flags);

    [DllImport(LibSystem, EntryPoint = "renameatx_np", SetLastError = true)]
    private static extern int RenameAt(SafeFileHandle from, string source, SafeFileHandle to, string target, int flags);

    [DllImport(LibSystem, EntryPoint = "unlinkat", SetLastError = true)]
    private static extern int UnlinkAt(SafeFileHandle directory, string name, int flags);
}
