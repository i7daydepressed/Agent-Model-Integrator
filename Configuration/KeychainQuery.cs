using System.Runtime.InteropServices;

namespace Ami.Configuration;

internal sealed class KeychainQuery : IDisposable {
    internal const string Security = "/System/Library/Frameworks/Security.framework/Security";
    internal const string Core = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private static readonly nint SecurityLibrary = OperatingSystem.IsMacOS() ? NativeLibrary.Load(Security) : 0;
    private static readonly nint CoreLibrary = OperatingSystem.IsMacOS() ? NativeLibrary.Load(Core) : 0;
    public nint Handle { get; private set; }

    public KeychainQuery() {
        if (!OperatingSystem.IsMacOS()) {
            throw new PlatformNotSupportedException();
        }

        // с этими обработчиками словарь удерживает значения до своего освобождения
        nint keys = NativeLibrary.GetExport(CoreLibrary, "kCFTypeDictionaryKeyCallBacks");
        nint values = NativeLibrary.GetExport(CoreLibrary, "kCFTypeDictionaryValueCallBacks");
        // https://github.com/apple-oss-distributions/CF/blob/dc54c6bb1c1e5e0b9486c1d26dd5bef110b20bf3/CFDictionary.c#L280-L294
        Handle = CFDictionaryCreateMutable(0, 0, keys, values);
        if (Handle == 0) {
            throw new IOException();
        }
    }

    public void SetConstant(string name, string symbol) {
        Set(name, Constant(SecurityLibrary, symbol));
    }

    public void SetBoolean(string name, bool value) {
        Set(name, Constant(CoreLibrary, value ? "kCFBooleanTrue" : "kCFBooleanFalse"));
    }

    public void SetText(string name, string text) {
        const uint utf8 = 0x08000100;
        SetCreated(name, CFStringCreateWithCString(0, text, utf8));
    }

    public void SetData(byte[] bytes) {
        // https://github.com/apple-oss-distributions/CF/blob/dc54c6bb1c1e5e0b9486c1d26dd5bef110b20bf3/CFData.c#L448-L454
        SetCreated("kSecValueData", CFDataCreate(0, bytes, bytes.Length));
    }

    public void RestrictTo(nint keychain, bool adding) {
        if (adding) {
            Set("kSecUseKeychain", keychain);
        } else {
            nint callbacks = NativeLibrary.GetExport(CoreLibrary, "kCFTypeArrayCallBacks");
            SetCreated("kSecMatchSearchList", CFArrayCreate(0, [keychain], 1, callbacks));
        }
    }

    public static string ReadData(nint data, int limit) {
        if (data == 0 || CFGetTypeID(data) != CFDataGetTypeID()) {
            throw new InvalidDataException();
        }
        nint size = CFDataGetLength(data);
        if (size < 1 || size > limit) {
            throw new InvalidDataException();
        }
        return Marshal.PtrToStringUTF8(CFDataGetBytePtr(data), (int)size);
    }

    private static nint Constant(nint library, string symbol) {
        nint pointer = NativeLibrary.GetExport(library, symbol);
        return Marshal.ReadIntPtr(pointer);
    }

    private void Set(string name, nint value) {
        nint key = Constant(SecurityLibrary, name);
        if (key == 0 || value == 0) {
            throw new IOException();
        }
        CFDictionarySetValue(Handle, key, value);
    }

    private void SetCreated(string name, nint value) {
        if (value == 0) {
            throw new IOException();
        }
        try {
            Set(name, value);
        } finally {
            CFRelease(value);
        }
    }

    public void Dispose() {
        if (Handle != 0) {
            CFRelease(Handle);
            Handle = 0;
        }
    }

    [DllImport(Core)]
    private static extern nint CFDictionaryCreateMutable(nint allocator, nint capacity, nint keys, nint values);

    [DllImport(Core)]
    private static extern void CFDictionarySetValue(nint dictionary, nint key, nint value);

    [DllImport(Core)]
    private static extern nint CFStringCreateWithCString(nint allocator, string text, uint encoding);

    [DllImport(Core)]
    private static extern nint CFDataCreate(nint allocator, byte[] bytes, nint length);

    [DllImport(Core)]
    private static extern nint CFArrayCreate(nint allocator, nint[] values, nint count, nint callbacks);

    [DllImport(Core)]
    private static extern nuint CFGetTypeID(nint value);

    [DllImport(Core)]
    private static extern nuint CFDataGetTypeID();

    [DllImport(Core)]
    private static extern nint CFDataGetLength(nint data);

    [DllImport(Core)]
    private static extern nint CFDataGetBytePtr(nint data);

    [DllImport(Core)]
    internal static extern void CFRelease(nint value);
}
