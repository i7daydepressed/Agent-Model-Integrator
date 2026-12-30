using System.Runtime.InteropServices;

namespace Ami.Configuration;

internal sealed class KeyOwnerNative {
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void OwnerResult(long id, int confirmed);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void OwnerLock(long id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate nint Create(long id, OwnerResult callback);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate nint Observe(long id, OwnerLock callback);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void NativeAction(nint handle);

    // загружаем только библиотеку рядом с бинарником
    private readonly nint module;
    public Create CreateRequest { get; }
    public NativeAction StartRequest { get; }
    public NativeAction CancelRequest { get; }
    public NativeAction ReleaseRequest { get; }
    public Observe StartWatch { get; }
    public NativeAction StopWatch { get; }

    public KeyOwnerNative() {
        string library = Path.Combine(AppContext.BaseDirectory, "libAmiOwner.dylib");
        module = NativeLibrary.Load(library);
        try {
            CreateRequest = Export<Create>("ami_owner_request_create");
            StartRequest = Export<NativeAction>("ami_owner_request_start");
            CancelRequest = Export<NativeAction>("ami_owner_request_cancel");
            ReleaseRequest = Export<NativeAction>("ami_owner_request_release");
            StartWatch = Export<Observe>("ami_owner_watch_start");
            StopWatch = Export<NativeAction>("ami_owner_watch_stop");
        } catch {
            NativeLibrary.Free(module);
            throw;
        }
        // библиотека остается загруженной до выхода процесса
    }

    private T Export<T>(string name) where T : Delegate {
        nint address = NativeLibrary.GetExport(module, name);
        return Marshal.GetDelegateForFunctionPointer<T>(address);
    }
}
