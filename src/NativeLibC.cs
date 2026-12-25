using System;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Emby.YouTubePlugin
{
    // [DllImport("libc")] lets .NET probe "libc.so", "liblibc.so", "libc" and
    // "liblibc". On glibc systems without development headers (for example
    // Synology DSM) none of these exist: only the versioned "libc.so.6" does,
    // and every call throws DllNotFoundException. That broke the personal
    // settings store (503 on MySettings) and Harmony's MonoMod backend, which
    // also binds "libc", so no hook could be installed.
    // The resolver maps the bare name to the real C library and otherwise
    // leaves the default probing untouched.
    internal static class NativeLibC
    {
        private static readonly string[] LinuxCandidates = { "libc.so.6", "libc.so" };
        private static readonly string[] MacCandidates = { "/usr/lib/libSystem.B.dylib", "libSystem.dylib" };

        internal static void Register(Assembly? assembly)
        {
            if (assembly == null || OperatingSystem.IsWindows())
                return;
            try
            {
                NativeLibrary.SetDllImportResolver(assembly, Resolve);
            }
            catch (InvalidOperationException)
            {
                // A resolver is already registered for this assembly (by us
                // earlier, or by the library itself): keep that one.
            }
            catch (ArgumentException)
            {
            }
        }

        // Innermost exception as "Type: message", so a wrapped
        // DllNotFoundException names the library that is missing.
        internal static string Describe(Exception error)
        {
            while (error.InnerException != null)
                error = error.InnerException;
            return error.GetType().Name + ": " + error.Message;
        }

        private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
        {
            if (!string.Equals(libraryName, "libc", StringComparison.Ordinal))
                return IntPtr.Zero;

            if (NativeLibrary.TryLoad(libraryName, assembly, searchPath, out var handle))
                return handle;

            var candidates = OperatingSystem.IsMacOS() ? MacCandidates : LinuxCandidates;
            foreach (var candidate in candidates)
            {
                if (NativeLibrary.TryLoad(candidate, out handle))
                    return handle;
            }
            return IntPtr.Zero;
        }
    }
}
