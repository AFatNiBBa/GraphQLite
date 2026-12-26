using System.Runtime.InteropServices;

namespace GraphQLite.NodeJs;

/// <summary>The part of Node-API that the addon uses. The functions are exported by the program that loaded it.</summary>
internal static unsafe partial class Napi
{
    private const string Host = "node-host";

    /// <summary>Must be called before the functions.</summary>
    static Napi() => NativeLibrary.SetDllImportResolver(typeof(Napi).Assembly, static (name, _, _) =>
        name == Host ? NativeLibrary.GetMainProgramHandle() : 0);

    [LibraryImport(Host)] public static partial int napi_create_function(nint env, byte* name, nuint length, delegate* unmanaged[Cdecl]<nint, nint, nint> cb, nint data, out nint result);
    [LibraryImport(Host)] public static partial int napi_set_named_property(nint env, nint obj, byte* name, nint value);
    [LibraryImport(Host)] public static partial int napi_get_cb_info(nint env, nint info, ref nuint argc, nint* argv, nint* self, nint* data);
    [LibraryImport(Host)] public static partial int napi_typeof(nint env, nint value, out int type);
    [LibraryImport(Host)] public static partial int napi_get_value_string_utf16(nint env, nint value, char* buf, nuint size, out nuint length);
    [LibraryImport(Host)] public static partial int napi_get_value_int32(nint env, nint value, out int result);
    [LibraryImport(Host)] public static partial int napi_get_buffer_info(nint env, nint value, out byte* data, out nuint length);
    [LibraryImport(Host)] public static partial int napi_create_buffer_copy(nint env, nuint length, byte* data, nint* copy, out nint result);
    [LibraryImport(Host)] public static partial int napi_create_int32(nint env, int value, out nint result);
    [LibraryImport(Host)] public static partial int napi_get_undefined(nint env, out nint result);
    [LibraryImport(Host)] public static partial int napi_create_string_utf16(nint env, char* s, nuint length, out nint result);
    [LibraryImport(Host)] public static partial int napi_create_error(nint env, nint code, nint message, out nint result);
    [LibraryImport(Host)] public static partial int napi_throw(nint env, nint error);
    [LibraryImport(Host)] public static partial int napi_create_promise(nint env, out nint deferred, out nint promise);
    [LibraryImport(Host)] public static partial int napi_resolve_deferred(nint env, nint deferred, nint value);
    [LibraryImport(Host)] public static partial int napi_reject_deferred(nint env, nint deferred, nint error);
    [LibraryImport(Host)] public static partial int napi_add_env_cleanup_hook(nint env, delegate* unmanaged[Cdecl]<nint, void> hook, nint arg);
    [LibraryImport(Host)] public static partial int napi_create_threadsafe_function(nint env, nint func, nint resource, nint name, nuint maxQueue, nuint threads,
        nint finalizeData, nint finalize, nint context, delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void> callJs, out nint result);
    [LibraryImport(Host)] public static partial int napi_call_threadsafe_function(nint function, nint data, int blocking);
    [LibraryImport(Host)] public static partial int napi_ref_threadsafe_function(nint env, nint function);
    [LibraryImport(Host)] public static partial int napi_unref_threadsafe_function(nint env, nint function);

    public static nint String(nint env, string s)
    {
        fixed (char* p = s)
        {
            napi_create_string_utf16(env, p, (nuint)s.Length, out var v);
            return v;
        }
    }

    public static nint Undefined(nint env)
    {
        napi_get_undefined(env, out var v);
        return v;
    }

    /// <summary>A JavaScript <c>Error</c> whose <c>code</c> is the name of the exception.</summary>
    public static nint Error(nint env, Exception e)
    {
        napi_create_error(env, String(env, e.GetType().Name), String(env, e.Message), out var v);
        return v;
    }
}
