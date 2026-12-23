using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;
using MediaBrowser.Model.Session;
using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;

namespace Emby.YouTubePlugin;

// The query, view and DTO hooks hide a personal folder wherever Emby lists or
// describes items for a user. Many routes do neither: /Items/{Id}/Ancestors
// may build its DTOs without a user, and PlaybackInfo, streams, downloads,
// playback reports and sync jobs take the bare item id. Ids are consecutive
// numbers, so every signed-in user could read titles from another user's
// folder and play its videos.
//
// Each route that needs a sign-in calls AuthenticatedAttribute.AuthService
// after its request object is filled and before the service runs. The property
// is public API, so one wrapper covers them all, also those of later Emby
// versions, without a Harmony patch and outside any open database read.
internal sealed class YouTubePersonalRequestGuard : IAuthService
{
    // Only behind these segments {Id} is a library item. Sessions, sync jobs,
    // devices and timers count on their own and can share a folder's number.
    private static readonly Regex ItemRoute = new(
        @"/(Items|Videos|Audio|PlayingItems|PlayedItems|FavoriteItems|Playlists|Collections|Shows|Movies|Trailers|Albums|Artists|Songs|Games)/\{Id\}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> ItemProperties = new();
    private static int _failureLogged;

    private readonly IAuthService _inner;
    private readonly IAuthorizationContext _authorization;
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;

    private YouTubePersonalRequestGuard(IAuthService inner, IAuthorizationContext authorization, ILibraryManager library, IUserManager users)
    {
        _inner = inner;
        _authorization = authorization;
        _library = library;
        _users = users;
    }

    internal static void Install(ILibraryManager library, IUserManager users)
    {
        var inner = AuthenticatedAttribute.AuthService;
        if (inner is YouTubePersonalRequestGuard) return;
        var authorization = Plugin.ResolveService<IAuthorizationContext>();
        if (inner == null || authorization == null)
        {
            YouTubeChannel.LogPublic("[YT] Personal folders are not guarded against direct item requests; Emby's sign-in service is unavailable.");
            return;
        }
        AuthenticatedAttribute.AuthService = new YouTubePersonalRequestGuard(inner, authorization, library, users);
    }

    internal static void Remove()
    {
        // A wrapper that another plugin put around this one stays in place.
        if (AuthenticatedAttribute.AuthService is YouTubePersonalRequestGuard guard)
            AuthenticatedAttribute.AuthService = guard._inner;
    }

    public void Authenticate(IRequest request, IAuthenticationAttributes attributes)
    {
        _inner.Authenticate(request, attributes);
        if (request.Dto is not { } dto) return;
        bool hidden = false;
        try { hidden = NamesHiddenItem(request, dto); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // The route repeats the same lookups and reports its own error.
            if (Interlocked.Exchange(ref _failureLogged, 1) == 0)
                YouTubeChannel.LogPublic("[YT] Personal item check failed for " + dto.GetType().Name + " (" + error.GetType().Name + ").");
        }
        // Same answer as for an id that does not exist.
        if (hidden) throw new ResourceNotFoundException(ResourceExceptionType.LibraryItem, string.Empty);
    }

    private bool NamesHiddenItem(IRequest request, object dto)
    {
        var properties = ItemProperties.GetOrAdd(dto.GetType(), FindItemProperties);
        if (properties.Length == 0) return false;
        var viewer = Viewer(request, dto);
        if (viewer <= 0) return false;
        return properties.SelectMany(property => Ids(property.GetValue(dto))).Distinct()
            .Any(id => Find(id) is { } item && !YouTubePersonalVisibility.CanSee(item, viewer));
    }

    // The user in whose view the request acts, as Emby resolves it: always the
    // own user, except for administrators and API keys, which may name one.
    // Without a named user they keep the unrestricted view of a server admin.
    private long Viewer(IRequest request, object dto)
    {
        var user = _authorization.GetAuthorizationInfo(request)?.User;
        if (user != null && user.Policy?.IsAdministrator != true) return user.InternalId;
        var named = dto.GetType().GetProperties().FirstOrDefault(property => property.Name == "UserId" && property.CanRead);
        return _users.GetUserById(Convert.ToString(named?.GetValue(dto), CultureInfo.InvariantCulture))?.InternalId ?? 0;
    }

    private static PropertyInfo[] FindItemProperties(Type type)
    {
        // A stop always has to arrive. Otherwise a folder that is revoked
        // during playback leaves the session and its transcode running.
        if (typeof(PlaybackStopInfo).IsAssignableFrom(type)) return Array.Empty<PropertyInfo>();
        var routes = type.GetCustomAttributes<RouteAttribute>(true).Select(route => route.Path ?? string.Empty).ToArray();
        bool Below(string segment) => routes.Any(route => route.Contains(segment, StringComparison.OrdinalIgnoreCase));
        // Emby serves item images without a sign-in; refusing them only to
        // signed-in users would protect nothing.
        if (Below("/Images/{Type}")) return Array.Empty<PropertyInfo>();
        return type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.CanRead && property.GetIndexParameters().Length == 0 && property.Name switch
            {
                "Id" => routes.Any(ItemRoute.IsMatch),
                // Moving a playlist entry names the entry, not the item.
                "ItemId" => !Below("/Playlists/"),
                // Emby prefers the item of a media source id over the item id.
                "MediaSourceId" => true,
                // Queries leave hidden items out in the database and keep the
                // rest; home sections are numbered separately.
                "Ids" or "ItemIds" => !typeof(BaseItemsRequest).IsAssignableFrom(type) && !Below("/HomeSections/"),
                _ => false
            }).ToArray();
    }

    private static IEnumerable<string> Ids(object? value) => value switch
    {
        null => Enumerable.Empty<string>(),
        string text => text.Split(new[] { ',', '|' }, StringSplitOptions.RemoveEmptyEntries),
        IEnumerable list => list.Cast<object?>().SelectMany(Ids),
        _ => new[] { Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty }
    };

    // Reads an id exactly like Emby: short numbers are internal ids, anything
    // else a GUID. Other values (YouTube's media source ids) name no item.
    private BaseItem? Find(string id)
    {
        if (id.StartsWith(BaseItem.MediaSourceIdPrefix, StringComparison.OrdinalIgnoreCase))
            id = id.Substring(BaseItem.MediaSourceIdPrefix.Length);
        if (id.Length < 32 && long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
            return number > 0 ? _library.GetItemById(number) : null;
        return Guid.TryParse(id, out var guid) && guid != Guid.Empty ? _library.GetItemById(guid) : null;
    }
}
