using System;
using System.IO;
using System.Linq;
using System.Reflection;

namespace Emby.YouTubePlugin
{
    // Harmony 2.3+ merges MonoMod.Core. On Linux, MonoMod needs a small native
    // exception helper before it can patch anything. It extracts that helper
    // from its own resources to the hard-coded template /tmp/mm-exhelper.so.XXXXXX
    // (TMPDIR is ignored) and dlopens it. Where /tmp is mounted noexec
    // (Synology DSM, hardened servers), dlopen fails with "failed to map segment
    // from shared object" and every hook throws DllNotFoundException. The same
    // happens when /tmp is full or read-only at that moment.
    //
    // MonoMod creates the helper once per process and caches it in
    // LinuxSystem.lazyNativeExceptionHelper, and PosixExceptionHelper.CreateHelper
    // takes any file path. So when the default path fails, extract the same
    // resource into Emby's data folder (same volume as Emby's own binaries, so
    // executable) and store the result in that field. All members are private to
    // the embedded Harmony build; any mismatch leaves MonoMod's own behaviour as is.
    internal static class HarmonyNativeHelper
    {
        private static readonly object Gate = new();
        private static bool _done;

        internal static void EnsureLoaded(Assembly? harmony, string? dataPath, Action<string> log)
        {
            if (harmony == null || !OperatingSystem.IsLinux())
                return;
            lock (Gate)
            {
                if (_done)
                    return;
                try
                {
                    _done = TryEnsure(harmony, dataPath, log);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    _done = true;
                    log("[YT] Harmony native helper fallback failed (" + NativeLibC.Describe(error) + ").");
                }
            }
        }

        private static bool TryEnsure(Assembly harmony, string? dataPath, Action<string> log)
        {
            const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
            var tripleType = harmony.GetType("MonoMod.Core.Platforms.PlatformTriple");
            var linuxType = harmony.GetType("MonoMod.Core.Platforms.Systems.LinuxSystem");
            var helperType = harmony.GetType("MonoMod.Core.Platforms.Systems.PosixExceptionHelper");
            var archType = harmony.GetType("MonoMod.Core.Platforms.IArchitecture");
            var systemType = harmony.GetType("MonoMod.Core.Platforms.ISystem");
            var runtimeType = harmony.GetType("MonoMod.Core.Platforms.IRuntime");
            if (tripleType == null || linuxType == null || helperType == null || archType == null || systemType == null || runtimeType == null)
                return true; // Not the MonoMod we know: leave it alone.

            var current = tripleType.GetProperty("Current", any);
            var lazyCurrent = tripleType.GetField("lazyCurrent", any);
            var systemProperty = tripleType.GetProperty("System", any);
            var archProperty = tripleType.GetProperty("Architecture", any);
            var createSystem = tripleType.GetMethod("CreateCurrentSystem", any, null, Type.EmptyTypes, null);
            var createArch = tripleType.GetMethod("CreateCurrentArchitecture", any, null, new[] { systemType }, null);
            var createRuntime = tripleType.GetMethod("CreateCurrentRuntime", any, null, new[] { systemType, archType }, null);
            var ctor = tripleType.GetConstructor(any, null, new[] { archType, systemType, runtimeType }, null);
            var lazyCurrentLock = tripleType.GetField("lazyCurrentLock", any);
            var cache = linuxType.GetField("lazyNativeExceptionHelper", any);
            // Harmony 2.4.3 added a third parameter (delete the file after loading).
            // Another plugin can have loaded that version before this one.
            var create = helperType.GetMethods(any).SingleOrDefault(method => method.Name == "CreateHelper"
                && method.GetParameters() is { Length: 2 or 3 } parameters
                && parameters[0].ParameterType == archType && parameters[1].ParameterType == typeof(string)
                && (parameters.Length == 2 || parameters[2].ParameterType == typeof(bool)));
            if (current == null || lazyCurrent == null || systemProperty == null || archProperty == null || createSystem == null
                || createArch == null || createRuntime == null || ctor == null || lazyCurrentLock?.GetValue(null) == null
                || cache == null || create == null)
            {
                log("[YT] Harmony native helper: unknown MonoMod layout, keeping the default.");
                return true;
            }

            // MonoMod's default works wherever /tmp takes the file and allows
            // executable mappings. Do not try it and fail: a failed
            // PlatformTriple.Current leaves MonoMod in a state where no platform
            // can be set any more.
            if (lazyCurrent.GetValue(null) != null || !TmpIsNoExec() && TmpTakesHelper(harmony))
                return true;
            // Repeat PlatformTriple.CreateCurrent step by step and fill the
            // helper cache before the runtime part asks for it.
            var system = Call(createSystem, null);
            if (system == null || !linuxType.IsInstanceOfType(system))
                return true;
            var arch = Call(createArch, null, system);
            if (!Install(harmony, dataPath, cache, create, system, arch, log))
                return true;
            var runtime = Call(createRuntime, null, system, arch);
            var triple = ctor.Invoke(new[] { arch, system, runtime });
            // PlatformTriple.Current returns this field once it is set.
            // SetPlatformTriple cannot be used: in this build it throws
            // "already initialized" exactly when no triple is set yet.
            lock (lazyCurrentLock.GetValue(null)!)
            {
                if (lazyCurrent.GetValue(null) == null)
                    lazyCurrent.SetValue(null, triple);
            }
            return true;
        }

        private static bool Install(Assembly harmony, string? dataPath, FieldInfo cache, MethodInfo create,
            object system, object? arch, Action<string> log)
        {
            var resource = RuntimeResource();
            if (resource == null || arch == null || string.IsNullOrEmpty(dataPath))
                return false;

            var directory = Path.Combine(dataPath, "youtube-native");
            Directory.CreateDirectory(directory);
            var file = Path.Combine(directory, "mm-exhelper-" + Guid.NewGuid().ToString("N") + ".so");
            using (var source = harmony.GetManifestResourceStream(resource))
            {
                if (source == null)
                    return false;
                using var target = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                source.CopyTo(target);
            }
            try
            {
                cache.SetValue(system, Call(create, null, new[] { arch, file, false }[..create.GetParameters().Length]));
            }
            finally
            {
                // dlopen keeps the mapping; the file itself is no longer needed.
                try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            log("[YT] Harmony native helper loaded from Emby's data folder (/tmp is full, read-only or does not allow executable code).");
            return true;
        }

        private static object? Call(MethodInfo method, object? target, params object?[] args)
        {
            try { return method.Invoke(target, args); }
            catch (TargetInvocationException error) when (error.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
                throw;
            }
        }

        // True when the mount holding /tmp carries the noexec option.
        internal static bool TmpIsNoExec()
        {
            try
            {
                string? bestPoint = null;
                var bestNoExec = false;
                foreach (var line in File.ReadLines("/proc/self/mountinfo"))
                {
                    // id parent major:minor root mountpoint options ...
                    var fields = line.Split(' ');
                    if (fields.Length < 6)
                        continue;
                    var point = fields[4].Replace("\\040", " ");
                    var covers = point == "/" || point == "/tmp" || "/tmp".StartsWith(point + "/", StringComparison.Ordinal);
                    if (!covers || (bestPoint != null && point.Length < bestPoint.Length))
                        continue;
                    bestPoint = point;
                    bestNoExec = fields[5].Split(',').Contains("noexec");
                }
                return bestNoExec;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        // Writes what MonoMod is going to write there and deletes it again.
        private static bool TmpTakesHelper(Assembly harmony)
        {
            try
            {
                using var source = RuntimeResource() is { } resource ? harmony.GetManifestResourceStream(resource) : null;
                if (source == null)
                    return true;
                using var target = new FileStream("/tmp/mm-exhelper-" + Guid.NewGuid().ToString("N"), FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, 4096, FileOptions.DeleteOnClose);
                source.CopyTo(target);
                target.Flush(true);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static string? RuntimeResource()
        {
            return System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture switch
            {
                System.Runtime.InteropServices.Architecture.X64 => "exhelper_linux_x86_64.so",
                System.Runtime.InteropServices.Architecture.Arm64 => "exhelper_linux_arm64.so",
                _ => null
            };
        }

    }
}
