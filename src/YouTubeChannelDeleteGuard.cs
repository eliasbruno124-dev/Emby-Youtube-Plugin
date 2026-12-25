using System.Reflection;
using MediaBrowser.Controller.Persistence;

namespace Emby.YouTubePlugin;

// Keeps Emby from deleting the whole YouTube channel by accident.
//
// At the end of its task "Refresh Internet Channels" Emby deletes every channel
// the task did not get through. That includes a task an administrator stopped
// or a server shutdown ended while it waited for this plugin's own scan, and a
// moment in which the database was busy. All folders and videos would go with
// the channel and their watched state with them; the next scan could only
// create new ones. The channel belongs to the installed plugin, so nothing else
// deletes it. Without the plugin Emby removes it at the next run of that task.
internal static class YouTubeChannelDeleteGuard
{
    private const string HarmonyId = "emby.youtubeplugin.channel-delete-guard";
    private static bool _installed;

    // Never removed again: the server shutdown is one of the cases.
    internal static void Install(Type? harmonyType, Type? harmonyMethodType)
    {
        if (_installed) return;
        try
        {
            var repository = Plugin.ResolveService<IItemRepository>()?.GetType()
                ?? throw new InvalidOperationException("item repository missing");
            var map = repository.GetInterfaceMap(typeof(IItemRepository));
            var target = map.TargetMethods[Array.FindIndex(map.InterfaceMethods, method => method.Name == "DeleteItems"
                && method.GetParameters().Select(parameter => parameter.ParameterType).SequenceEqual(new[] { typeof(long[]) }))];
            EmbyPatchSafety.RequirePatchable(new[] { target });
            var patch = harmonyType!.GetMethods().Single(method => method.Name == "Patch"
                && method.GetParameters() is { Length: >= 3 } parameters && parameters[0].ParameterType == typeof(MethodBase)
                && parameters.Any(parameter => parameter.Name == "prefix"));
            var prefix = Activator.CreateInstance(harmonyMethodType!,
                typeof(YouTubeChannelDeleteGuard).GetMethod(nameof(DeletePrefix), BindingFlags.NonPublic | BindingFlags.Static));
            patch.Invoke(Activator.CreateInstance(harmonyType, HarmonyId), patch.GetParameters()
                .Select((parameter, index) => index == 0 ? target : parameter.Name == "prefix" ? prefix : null).ToArray());
            _installed = true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            YouTubeChannel.LogPublic("[YT] The channel is not protected against deletion by a stopped channel task on this Emby version ("
                + error.GetType().Name + ").");
        }
    }

    // An exception, because Emby would otherwise go on and remove the images
    // and report the items as deleted.
    private static void DeletePrefix(long[] __0)
    {
        var channel = YouTubePersonalCatalog.ChannelId;
        if (channel <= 0 || __0 == null || Array.IndexOf(__0, channel) < 0) return;
        YouTubeChannel.LogPublic("[YT] Emby wanted to delete the YouTube channel after an unfinished channel task. The channel stays.");
        throw new OperationCanceledException("The YouTube channel stays as long as its plugin is installed.");
    }
}
