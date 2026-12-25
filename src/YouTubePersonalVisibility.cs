using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Data;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Library;
using MediaBrowser.Model.Querying;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;

namespace Emby.YouTubePlugin
{
    // Presentation isolation for this provider's opaque personal folder tree.
    // This is not DRM for public YouTube videos, nor a restriction on Emby's
    // administrator impersonation. User is the native, server-authorized User.
    internal static class YouTubePersonalVisibility
    {
        private const string Prefix = "personal_x_";
        private static readonly object Sync = new();
        private static volatile State? _state;
        private static volatile bool _ready;
        private static bool _installed;
        private static readonly HashSet<MethodInfo> InstalledTargets = new();

        internal static bool IsReady => _ready;

        // Emby's answers leave out what a user may not see. True with only a
        // part of the hooks too, when no new personal folder is created.
        internal static bool HidesItems => _state != null && _hidesItems;
        private static volatile bool _hidesItems;

        // Must be called before the provider returns any personal root. Only a
        // negative initial scan is cached; positive lineage and authorization
        // are never cached, so added folders and permission changes cannot leak.
        internal static void MarkPersonalContent()
        {
            var state = _state;
            if (state != null) Interlocked.Exchange(ref state.Presence, 2);
        }

        // Caller first removes this adapter's Harmony ID. Never leave callbacks
        // or a successful readiness flag from a previous plugin lifetime behind.
        internal static void Shutdown()
        {
            lock (Sync)
            {
                _ready = _hidesItems = false;
                _installed = false;
                _state = null;
                InstalledTargets.Clear();
                _snapshotTimer?.Dispose();
                _snapshotTimer = null;
                _snapshot = null;
                KnownUsers.Clear();
            }
        }

        internal static bool Initialize(ILibraryManager library, IUserViewManager views,
            IDtoService dto, Func<long> channelId, Func<string, long, bool> authorize)
        {
            ArgumentNullException.ThrowIfNull(library);
            ArgumentNullException.ThrowIfNull(views);
            ArgumentNullException.ThrowIfNull(dto);
            Configure(library.GetType(), views.GetType(), dto.GetType(),
                (query, context, cancellation) => library.GetInternalItemIds(query, context!, cancellation),
                (id, context) => context == null ? library.GetItemById(id) : library.GetItemById(id, context),
                channelId, authorize);
            return IsReady;
        }

        // Delegates keep native reads explicit and let isolated tests exercise
        // the production adapter against the installed server's real types.
        internal static void Configure(Type libraryType, Type viewsType, Type dtoType,
            Func<InternalItemsQuery, IDataContext?, CancellationToken, long[]> read,
            Func<long, IDataContext?, BaseItem?> lookup, Func<long> channelId, Func<string, long, bool> authorize)
        {
            ArgumentNullException.ThrowIfNull(read);
            ArgumentNullException.ThrowIfNull(lookup);
            ArgumentNullException.ThrowIfNull(channelId);
            ArgumentNullException.ThrowIfNull(authorize);
            lock (Sync)
            {
                _state = new State(libraryType, viewsType, dtoType, read, lookup, channelId, authorize);
                _ready = _installed && FindTargets(libraryType, viewsType, dtoType).Length == 4;
            }
        }

        internal static int Install(object harmony, Type harmonyMethodType)
        {
            lock (Sync)
            {
                if (_installed) return _ready ? 4 : 0;
                _ready = false;
                var state = _state;
                if (state == null) return 0;
                try
                {
                    var targets = CandidateTargets(state.LibraryType, state.ViewsType, state.DtoType);
                    bool complete = FindTargets(state.LibraryType, state.ViewsType, state.DtoType).Length == 4;
                    var patch = harmony.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
                        .SingleOrDefault(method => method.Name == "Patch"
                            && method.GetParameters().Length >= 3
                            && method.GetParameters()[0].ParameterType == typeof(MethodBase)
                            && method.GetParameters().Any(parameter => parameter.Name == "prefix")
                            && method.GetParameters().Any(parameter => parameter.Name == "postfix"));
                    if (patch == null) return 0;
                    // Each hook hides something of its own, so a protected one
                    // must not take the others with it.
                    for (int i = 1; i < targets.Length; i++)
                        try { EmbyPatchSafety.RequirePatchable(new[] { targets[i] }); }
                        catch (InvalidOperationException)
                        {
                            targets[i] = null;
                            complete = false;
                        }
                    void Apply(MethodInfo target, string handlerName, bool postfix)
                    {
                        if (InstalledTargets.Contains(target)) return;
                        var handler = typeof(YouTubePersonalVisibility).GetMethod(handlerName, BindingFlags.NonPublic | BindingFlags.Static)!;
                        var descriptor = Activator.CreateInstance(harmonyMethodType, handler)
                            ?? throw new InvalidOperationException("Native visibility patch unavailable.");
                        var parameters = patch.GetParameters();
                        var arguments = new object?[parameters.Length];
                        arguments[0] = target;
                        for (int j = 1; j < parameters.Length; j++)
                            if (parameters[j].Name == (postfix ? "postfix" : "prefix")) arguments[j] = descriptor;
                        patch.Invoke(harmony, arguments);
                        InstalledTargets.Add(target);
                    }
                    string[] handlers = { nameof(QueryPostfix), nameof(ViewsPostfix), nameof(OneDtoPrefix), nameof(ManyDtoPrefix) };
                    // The query hook last: it fails first on a new Emby build,
                    // and the others hide the items without it.
                    for (int i = targets.Length - 1; i >= 0; i--)
                    {
                        if (i == 1) _hidesItems = targets[2] != null && targets[3] != null;
                        if (targets[i] == null || i == 0 && !complete) continue;
                        if (i > 0)
                        {
                            Apply(targets[i]!, handlers[i], i < 2);
                            continue;
                        }
                        try
                        {
                            EmbyPatchSafety.RequirePatchable(new[] { targets[0] });
                            Apply(targets[0]!, handlers[0], true);
                        }
                        catch (Exception error) when (error is not OutOfMemoryException)
                        {
                            // The library manager cannot be patched in this Emby
                            // build. Guard the repository's WHERE builder from a
                            // folder snapshot instead (see WherePrefix).
                            var where = WhereClauses(state.LibraryType.Assembly) ?? throw new InvalidOperationException("WHERE builder missing.");
                            EmbyPatchSafety.RequirePatchable(new[] { where });
                            Apply(where, nameof(WherePrefix), false);
                            _snapshotTimer ??= new Timer(RefreshSnapshot, null, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
                            YouTubeChannel.LogPublic("[YT] Personal catalog visibility uses the snapshot fallback (" + error.GetType().Name + " on the library hook).");
                        }
                    }
                    int bindings = InstalledTargets.Count;
                    // Optional ones: without them a long exclusion is only slower,
                    // and a hidden folder fails the home page instead of its row.
                    void Optional(MethodInfo? target, string handlerName, bool postfix)
                    {
                        if (target == null) return;
                        try
                        {
                            EmbyPatchSafety.RequirePatchable(new[] { target });
                            Apply(target, handlerName, postfix);
                        }
                        catch (Exception error) when (error is not OutOfMemoryException) { }
                    }
                    if (complete)
                    {
                        Optional(ExclusionList(state.LibraryType.Assembly), nameof(ExclusionListPrefix), false);
                        Optional(HomeRows(), nameof(HomeRowsPostfix), true);
                    }
                    _installed = complete;
                    _ready = complete;
                    return bindings;
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    // Successful partial guards remain deny-only. The provider
                    // must not emit personal roots until all bindings are ready.
                    _ready = false;
                    return 0;
                }
            }
        }

        internal static MethodInfo[] FindTargets(Type library, Type views, Type dto)
        {
            var candidates = CandidateTargets(library, views, dto);
            if (candidates.Any(method => method == null) || library.Assembly != views.Assembly || library.Assembly != dto.Assembly)
                return Array.Empty<MethodInfo>();
            try
            {
                var parameters = new[] { typeof(InternalItemsQuery), typeof(IDataContext), typeof(CancellationToken) };
                var list = Exact(library, "GetItemList", typeof(BaseItem[]), parameters);
                var result = Exact(library, "GetItemsResult", typeof(QueryResult<BaseItem>), parameters);
                var where = WhereClauses(library.Assembly);
                // Structural checks work across operating systems and compatible
                // Emby builds. A matching name alone is not a supported binding.
                if (list == null || result == null || where == null
                    || !NormalizesBeforeRead(list, candidates[0]!) || !NormalizesBeforeRead(result, candidates[0]!))
                    return Array.Empty<MethodInfo>();
                var calls = Calls(where).ToArray();
                if (!calls.Any(method => method.DeclaringType == typeof(InternalItemsQuery) && method.Name == "get_ExcludeItemIds")
                    || !calls.Any(method => method.DeclaringType == typeof(InternalItemsQuery) && method.Name == "get_ExcludeParentIds")
                    || !calls.Any(method => method.Name == "GetParameterizedNotInOrEquals" && method.DeclaringType?.FullName == "Emby.Sqlite.BaseSqliteRepository"))
                    return Array.Empty<MethodInfo>();
                return candidates.Select(method => method!).ToArray();
            }
            catch (Exception error) when (error is not OutOfMemoryException) { return Array.Empty<MethodInfo>(); }
        }

        private static MethodInfo?[] CandidateTargets(Type library, Type views, Type dto)
        {
            // Emby 4.11.0.18+ obfuscates the implementation names, so the
            // types are the server's own implementations of the contracts
            // (the instances Emby injected) and private methods are found by
            // shape; the structural checks in FindTargets stay the proof.
            bool Native(Type type, string name, Type contract) => (type.FullName == name || !IsReadable(type.FullName))
                && type.Assembly.GetName().Name == "Emby.Server.Implementations" && contract.IsAssignableFrom(type);
            bool lib = Native(library, "Emby.Server.Implementations.Library.LibraryManager", typeof(ILibraryManager));
            bool view = Native(views, "Emby.Server.Implementations.Library.UserViewManager", typeof(IUserViewManager));
            bool dtos = Native(dto, "Emby.Server.Implementations.Dto.DtoService", typeof(IDtoService));
            return new[]
            {
                lib ? UserAndParents(library) : null,
                view ? Exact(views, "GetUserViews", typeof(Folder[]), typeof(UserViewQuery), typeof(User), typeof(Folder[]), typeof(IDataContext), typeof(CancellationToken)) : null,
                dtos ? Exact(dto, "GetBaseItemDto", typeof(BaseItemDto), typeof(BaseItem), typeof(DtoOptions), typeof(User), typeof(CancellationToken)) : null,
                dtos ? Exact(dto, "GetBaseItemDtos", typeof(BaseItemDto[]), typeof(BaseItem[]), typeof(DtoOptions), typeof(User), typeof(CancellationToken)) : null
            };
        }

        // Names made of letters, digits, dots, '+', '_' and '`' are real C#
        // names; obfuscated ones use invisible or punctuation characters.
        private static bool IsReadable(string? name) => !string.IsNullOrEmpty(name)
            && name.All(c => c < 128 && (char.IsLetterOrDigit(c) || c is '.' or '+' or '_' or '`'));

        private static readonly Type[] QueryShape = { typeof(InternalItemsQuery), typeof(IDataContext), typeof(CancellationToken) };

        // LibraryManager.SetUserAndParents(query, context, cancellation): by
        // name where readable, otherwise the one private void method of that
        // shape which both GetItemList and GetItemsResult call before they
        // read from the repository (FindTargets verifies that order).
        private static MethodInfo? UserAndParents(Type library)
        {
            var named = Exact(library, "SetUserAndParents", typeof(void), QueryShape);
            if (named != null) return named;
            var list = Exact(library, "GetItemList", typeof(BaseItem[]), QueryShape);
            var result = Exact(library, "GetItemsResult", typeof(QueryResult<BaseItem>), QueryShape);
            if (list == null || result == null) return null;
            try
            {
                var shaped = library.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly)
                    .Where(method => !IsReadable(method.Name) && method.ReturnType == typeof(void)
                        && method.GetParameters().Select(parameter => parameter.ParameterType).SequenceEqual(QueryShape))
                    .ToHashSet();
                var both = Calls(list).OfType<MethodInfo>().Where(shaped.Contains)
                    .Intersect(Calls(result).OfType<MethodInfo>().Where(shaped.Contains)).Distinct().ToArray();
                return both.Length == 1 ? Exact(library, both[0].Name, typeof(void), QueryShape) : null;
            }
            catch (Exception error) when (error is not OutOfMemoryException) { return null; }
        }

        private static readonly Type[] WhereShape = { typeof(InternalItemsQuery), typeof(List<KeyValuePair<string, string>>), typeof(string), typeof(bool) };

        // SqliteItemRepository.GetWhereClauses(query, parameters, prefix, flag, ...):
        // by name where readable, otherwise the single method of that shape on
        // the server's IItemRepository implementation. Emby 4.11.0.26 appended
        // two optional flags and 4.11.0.27 two more, so only the leading
        // parameters are fixed; the calls checked in FindTargets stay the proof.
        private static MethodInfo? WhereClauses(Assembly server)
        {
            static bool Matches(MethodInfo method)
            {
                if (method.ReturnType != typeof(List<string>) || method.IsAbstract || method.IsGenericMethod
                    || method.GetMethodBody() == null) return false;
                var parameters = method.GetParameters().Select(parameter => parameter.ParameterType).ToArray();
                return parameters.Take(WhereShape.Length).SequenceEqual(WhereShape)
                    && parameters.Skip(WhereShape.Length).All(type => type == typeof(bool) || type == typeof(bool?));
            }
            const BindingFlags declared = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly;
            var named = server.GetType("Emby.Server.Implementations.Data.SqliteItemRepository");
            MethodInfo[] matches;
            if (named != null)
                matches = named.GetMethods(declared).Where(method => method.Name == "GetWhereClauses" && Matches(method)).ToArray();
            else
            {
                Type[] types;
                try { types = server.GetTypes(); }
                catch (ReflectionTypeLoadException error) { types = error.Types.Where(type => type != null).ToArray()!; }
                matches = types.Where(type => type.IsClass && !type.IsAbstract && typeof(IItemRepository).IsAssignableFrom(type))
                    .SelectMany(type => type.GetMethods(declared)).Where(Matches).ToArray();
            }
            return matches.Length == 1 ? matches[0] : null;
        }

        // The helper that turns ExcludeItemIds and ExcludeParentIds into SQL.
        private static MethodInfo? ExclusionList(Assembly server) => WhereClauses(server) is { } where
            ? Calls(where).OfType<MethodInfo>().FirstOrDefault(method => method.Name == "GetParameterizedNotInOrEquals"
                && method.ReturnType == typeof(string) && method.GetParameters().Select(parameter => parameter.ParameterType)
                    .SequenceEqual(new[] { typeof(string), typeof(string), typeof(long[]), typeof(List<KeyValuePair<string, string>>) })) : null;

        // Emby grows this text by += and then finds each parameter by its name,
        // both quadratic: 190 ms per query for 6000 folders. Its GetInOrEquals
        // writes numbers straight into the statement; a long list does so here.
        private static bool ExclusionListPrefix(string __0, long[] __2, ref string __result)
        {
            if (__2 == null || __2.Length < 100) return true;
            __result = __0 + " not in (" + string.Join(",", __2.Select(id => id.ToString(CultureInfo.InvariantCulture))) + ")";
            return false;
        }

        // ContentService.GetHomeSections(user, saved rows, edit mode, display
        // mode, data context): the saved rows of a user with their folders.
        private static MethodInfo? HomeRows()
        {
            var service = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(assembly => assembly.GetName().Name == "Emby.Api")
                ?.GetType("Emby.Api.UserLibrary.ContentService");
            var matches = service?.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .Where(method => method.ReturnType == typeof(List<Tuple<ContentSection, BaseItem>>)
                    && method.GetParameters().Select(parameter => parameter.ParameterType)
                        .SequenceEqual(new[] { typeof(User), typeof(MediaBrowser.Model.Users.HomeSections), typeof(bool), typeof(string), typeof(IDataContext) })).ToArray();
            return matches?.Length == 1 ? matches[0] : null;
        }

        // Emby then describes the folder of every row in one answer, so a single
        // hidden folder turned the whole home page into a 404. The row goes; for
        // editing it stays without its folder, like the row of a deleted one, so
        // that the user can remove it. With a data context Emby asks for the
        // items of one row, and that query excludes them already.
        private static void HomeRowsPostfix(User __0, bool __2, IDataContext? __4, List<Tuple<ContentSection, BaseItem>> __result)
        {
            if (__4 != null || __result == null || !(__0?.InternalId > 0)) return;
            for (int i = __result.Count - 1; i >= 0; i--)
            {
                if (CanSee(__result[i].Item2, __0.InternalId)) continue;
                if (__2) __result[i] = Tuple.Create(__result[i].Item1, (BaseItem)null!);
                else __result.RemoveAt(i);
            }
        }

        private static bool NormalizesBeforeRead(MethodInfo method, MethodInfo normalize)
        {
            bool normalized = false, read = false;
            foreach (var call in Calls(method))
            {
                if (call == normalize) normalized = true;
                if (call.DeclaringType?.Name == "IItemRepository" && call.Name is "GetItemList" or "GetItems")
                {
                    if (!normalized) return false;
                    read = true;
                }
            }
            return normalized && read;
        }

        private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes).GetFields(BindingFlags.Static | BindingFlags.Public)
            .Where(field => field.FieldType == typeof(OpCode)).Select(field => (OpCode)field.GetValue(null)!)
            .ToDictionary(code => code.Value);

        private static IEnumerable<MethodBase> Calls(MethodInfo method)
        {
            var il = method.GetMethodBody()?.GetILAsByteArray() ?? throw new InvalidOperationException();
            for (int offset = 0; offset < il.Length;)
            {
                short value = il[offset++];
                if (value == 0xfe) value = (short)(0xfe00 | il[offset++]);
                var code = OpCodesByValue[value];
                int size = code.OperandType switch
                {
                    OperandType.InlineNone => 0,
                    OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                    OperandType.InlineVar => 2,
                    OperandType.InlineI8 or OperandType.InlineR => 8,
                    OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, offset),
                    _ => 4
                };
                if (code == OpCodes.Call || code == OpCodes.Callvirt)
                    yield return method.Module.ResolveMethod(BitConverter.ToInt32(il, offset))!;
                offset += size;
            }
        }

        private static MethodInfo? Exact(Type type, string name, Type result, params Type[] parameters)
        {
            var method = type.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, parameters, null);
            return method != null && method.DeclaringType == type && method.ReturnType == result
                && !method.IsAbstract && !method.IsGenericMethod && method.GetMethodBody() != null ? method : null;
        }

        private static void QueryPostfix(InternalItemsQuery __0, IDataContext? __1, CancellationToken __2)
            => GuardQuery(__0, __1, __2);

        internal static void GuardQuery(InternalItemsQuery query, IDataContext? context = null, CancellationToken cancellation = default)
        {
            var state = _state;
            // The native channel refresh intentionally materializes every user's
            // tree with no user. Filtering that refresh would delete other trees.
            long userId = query.User?.InternalId ?? 0;
            if (state == null || userId <= 0) return;
            long channel = state.ChannelId();
            if (channel <= 0) return;
            // The library root contains the channel, and Emby leaves the live TV
            // view out of its SQL. Only a folder with a parent narrows the query.
            var scope = Scope(query);
            bool all = scope.Length == 0 || scope.Any(id => id == channel
                || state.Lookup(id, context) is not { ParentId: > 0 } or UserView);
            var roots = all ? ReadRoots(state, channel, context, cancellation)
                : scope.Select(id => RootOf(state, channel, id, context)).Where(root => root != null && IsGuarded(root, channel)).ToArray()!;
            var denied = Denied(state, roots!, userId, cancellation);
            if (denied.Length == 0) return;
            // The channel's own page lists roots only.
            bool page = query.ParentIds is { Length: > 0 } parents && parents.All(id => id == channel);
            Exclude(query, denied, page ? Array.Empty<long>() : ReadFolders(state, denied, context, cancellation));
        }

        // Emby has already turned the request into the folders it reads below.
        // Personal folders anywhere else cannot appear in that result, so other
        // libraries and an opened folder do not pay for them.
        private static long[] Scope(InternalItemsQuery query) =>
            query.ParentIds is { Length: > 0 } parents ? parents : query.AncestorIds ?? Array.Empty<long>();

        private static BaseItem? RootOf(State state, long channel, long id, IDataContext? context)
        {
            var seen = new HashSet<long>();
            var item = state.Lookup(id, context);
            while (item != null && item.ParentId != channel && item.ParentId > 0 && seen.Add(item.InternalId))
                item = state.Lookup(item.ParentId, context);
            return item?.ParentId == channel ? item : null;
        }

        private static InternalItemsQuery Folders() => new()
        {
            IsFolder = true, GroupByPresentationUniqueKey = false, EnableTotalRecordCount = false,
            ForceOriginalFolders = true, SkipAncestorNormalization = true
        };

        // Every guarded tree hangs directly below the channel and has one answer
        // for all of its folders. IDs only: Emby keeps folder objects in its item
        // cache, which Lookup asks before it reads anything.
        private static BaseItem[] ReadRoots(State state, long channel, IDataContext? context, CancellationToken cancellation)
        {
            var query = Folders();
            query.ParentIds = new[] { channel };
            return state.Read(query, context, cancellation).Select(id => state.Lookup(id, context))
                .Where(item => item != null && IsGuarded(item, channel)).ToArray()!;
        }

        private static long[] ReadFolders(State state, long[] roots, IDataContext? context, CancellationToken cancellation)
        {
            var query = Folders();
            query.AncestorIds = roots;
            query.Recursive = true;
            return state.Read(query, context, cancellation);
        }

        private static long[] Denied(State state, BaseItem[] roots, long userId, CancellationToken cancellation)
        {
            // Each question reads the user's policy file and hashes channel names,
            // which took 57 of 70 ms with 1200 personal folders.
            var answers = new Dictionary<string, bool>(StringComparer.Ordinal);
            var denied = new List<long>();
            foreach (var root in roots)
            {
                cancellation.ThrowIfCancellationRequested();
                var question = Question(root.ExternalId);
                if (!answers.TryGetValue(question, out var allowed))
                    answers[question] = allowed = Allowed(state, root.ExternalId, userId);
                if (!allowed) denied.Add(root.InternalId);
            }
            return denied.ToArray();
        }

        // A channel token only decides through the profiles that still list the
        // channel, so roots which agree on that share the answer. The scope stays
        // part of the question: nothing of one user can be answered by another's.
        private static string Question(string externalId)
        {
            if (YouTubeChannelProvenance.TryParse(externalId, out var token, out _))
                return "shared " + YouTubePersonalProfiles.ListedBy(token);
            return YouTubePersonalCatalog.TryParse(externalId, out var scope, out var inner)
                && YouTubePersonalCatalog.TryParseOwn(inner, out token, out _)
                ? scope + " " + YouTubePersonalProfiles.ListedBy(token) : externalId;
        }

        private static long[] Join(long[]? ids, IEnumerable<long> more) =>
            (ids ?? Array.Empty<long>()).Concat(more).Distinct().ToArray();

        // These are native WHERE predicates, not page-size-changing result
        // filters. Existing caller exclusions, sort and paging are retained.
        // They name no more than needed: below a denied root every item has a
        // denied parent, and ParentIds only returns children of those folders.
        private static void Exclude(InternalItemsQuery query, long[] roots, long[] folders)
        {
            var parents = roots.Concat(folders);
            query.ExcludeItemIds = Join(query.ExcludeItemIds, roots);
            query.ExcludeParentIds = Join(query.ExcludeParentIds, query.ParentIds is { Length: > 0 } scope ? parents.Intersect(scope) : parents);
        }

        // Fallback for an Emby build whose library manager cannot be patched.
        // 4.11.0.24 was one until ObfuscatedNames. The guard then sits in the
        // repository's WHERE builder. That runs inside open database reads, and
        // reading there again deadlocked the server before (2.1.0.5). The prefix
        // therefore only uses a folder snapshot that a timer reads outside any
        // query. Between snapshots (at most SnapshotInterval) a new or newly
        // revoked folder can miss the query filter; the DTO and view hooks check
        // every item uncached and still hide it.
        private static readonly TimeSpan SnapshotInterval = TimeSpan.FromSeconds(15);
        // Folders and every known user's exclusions are computed together by the
        // timer, outside any query, and swapped in one step: the WHERE prefix
        // neither reads the library nor asks the user manager.
        private sealed record Snapshot(long Channel, IReadOnlyDictionary<long, (long[] Roots, long[] Folders)> Denied);
        private static volatile Snapshot? _snapshot;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte> KnownUsers = new();
        private static Timer? _snapshotTimer;
        private static int _refreshing;
        private static int _snapshotFailureLogged;

        private static void WherePrefix(InternalItemsQuery __0)
        {
            var state = _state;
            long userId = __0?.User?.InternalId ?? 0;
            if (state == null || userId <= 0) return;
            var snapshot = _snapshot;
            if (snapshot != null && snapshot.Channel > 0 && snapshot.Channel == state.ChannelId()
                && snapshot.Denied.TryGetValue(userId, out var denied))
            {
                // For every folder: which of them narrow the query needs a lookup.
                if (denied.Roots.Length > 0) Exclude(__0!, denied.Roots, denied.Folders);
                return;
            }
            // Unknown user or stale channel: schedule an immediate snapshot. Until
            // it lands, the uncached view and DTO hooks still hide the folders.
            KnownUsers.TryAdd(userId, 0);
            try { _snapshotTimer?.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan); } catch (ObjectDisposedException) { }
        }

        private static void RefreshSnapshot(object? ignored)
        {
            var state = _state;
            if (state == null || Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0) return;
            try
            {
                long channel = state.ChannelId();
                var roots = channel > 0 ? ReadRoots(state, channel, null, CancellationToken.None) : Array.Empty<BaseItem>();
                var denied = KnownUsers.Keys.ToDictionary(user => user, user =>
                {
                    var hidden = Denied(state, roots, user, CancellationToken.None);
                    return (hidden, hidden.Length > 0 ? ReadFolders(state, hidden, null, CancellationToken.None) : hidden);
                });
                // A plugin shutdown during the read must not publish into the
                // next lifetime.
                if (ReferenceEquals(_state, state)) _snapshot = new Snapshot(channel, denied);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (Interlocked.Exchange(ref _snapshotFailureLogged, 1) == 0)
                    YouTubeChannel.LogPublic("[YT] Personal visibility snapshot failed (" + error.GetType().Name + "); folders stay hidden by the item hooks.");
            }
            finally
            {
                Interlocked.Exchange(ref _refreshing, 0);
                try { if (ReferenceEquals(_state, state)) _snapshotTimer?.Change(SnapshotInterval, Timeout.InfiniteTimeSpan); }
                catch (ObjectDisposedException) { }
            }
        }

        // GetUserViews runs while its caller holds a pooled reader connection
        // (__3). A context-free GetItemById takes a second one and waits behind a queued
        // writer, the writer waits for the readers: the server stalled at 0 %
        // CPU (dump 2026-11-29: 64 of 72 waiting threads in this hook). The
        // ancestors are therefore read through __3, as Emby's UserRootFolder does.
        private static void ViewsPostfix(User __1, ref Folder[] __result, IDataContext? __3)
        {
            if (__1?.InternalId > 0 && __result != null)
                __result = __result.Where(item => CanSee(item, __1.InternalId, __3)).ToArray();
        }

        private static void OneDtoPrefix(ref BaseItem __0, User __2)
        {
            if (__2?.InternalId > 0)
            {
                if (!CanSee(__0, __2.InternalId))
                    throw new ResourceNotFoundException(ResourceExceptionType.LibraryItem, string.Empty);
                __0 = RequestItem(__0);
            }
        }

        private static void ManyDtoPrefix(ref BaseItem[] __0, User __2)
        {
            if (__2?.InternalId > 0 && __0 != null)
                __0 = __0.Where(item => CanSee(item, __2.InternalId)).Select(RequestItem).ToArray();
        }

        internal static bool CanSee(BaseItem? item, long userId, IDataContext? context = null)
        {
            var state = _state;
            if (item == null || userId <= 0) return true;
            if (state == null) return !LooksGuarded(item.ExternalId);
            long channel = state.ChannelId();
            var guarded = new List<string>();
            bool providerHint = false;
            var seen = new HashSet<long>();
            var cursor = item;
            // Ownership is meaningful only inside this provider's verified tree.
            while (cursor != null && (channel <= 0 || cursor.InternalId != channel) && seen.Add(cursor.InternalId))
            {
                // Emby loads the external id only for some queries.
                if (cursor.ExternalId == null && channel > 0 && cursor.ParentId == channel)
                    cursor = state.Lookup(cursor.InternalId, context) ?? cursor;
                providerHint |= LooksGuarded(cursor.ExternalId);
                if (IsGuarded(cursor, channel)) guarded.Add(cursor.ExternalId);
                // Parentless persons/genres/studios and incomplete unrelated
                // trees are native Emby content, not evidence of private data.
                // A provider-prefixed orphan remains denied. A complete known
                // foreign folder tree wins over coincidentally matching IDs.
                // While the channel id is still unknown (first second after
                // the channel is created) the tree cannot be verified: deny
                // anything that carries a provider prefix instead of trusting
                // the foreign-tree shortcut.
                if (cursor.ParentId <= 0)
                    return !providerHint || channel > 0 && cursor is Folder && !LooksGuarded(cursor.ExternalId);
                cursor = state.Lookup(cursor.ParentId, context);
            }
            if (channel > 0 && cursor?.InternalId == channel)
                return guarded.All(externalId => Allowed(state, externalId, userId));
            // Missing or cyclic ancestry only fails closed with an actual
            // provider prefix on this item or one of its observed ancestors.
            return !providerHint;
        }

        private static bool LooksGuarded(string? id) => id?.StartsWith(Prefix, StringComparison.Ordinal) == true
            || id?.StartsWith("personalshared_x_", StringComparison.Ordinal) == true
            || id?.StartsWith("channel_x_", StringComparison.Ordinal) == true;

        private static bool IsGuarded(BaseItem item, long channel) =>
            item.ExternalId?.StartsWith(Prefix, StringComparison.Ordinal) == true
            || item.ExternalId?.StartsWith("personalshared_x_", StringComparison.Ordinal) == true
            || item.ParentId == channel && item.ExternalId?.StartsWith("channel_x_", StringComparison.Ordinal) == true;

        // Builds before 2.0.14.2 gave videos of own subscriptions a studio.
        // Emby made a library-wide Studio item of it (visible to every user in
        // search and /Studios), and a channel refresh never clears a list that
        // is already stored. Clear the studios of every video below a
        // personal folder and delete a Studio item that nothing else uses any
        // more (a public channel of the same name keeps it). Runs in the
        // background, never inside a query hook.
        internal static int RepairPersonalStudios(ILibraryManager library, long channel, CancellationToken cancellation)
        {
            if (channel <= 0) return 0;
            var folders = library.GetItemList(new InternalItemsQuery
            {
                AncestorIds = new[] { channel }, IsFolder = true, Recursive = true,
                GroupByPresentationUniqueKey = false, EnableTotalRecordCount = false, ForceOriginalFolders = true
            }, cancellation);
            // Only folders of own subscriptions (personal_x_<scope>_own_...):
            // every folder of such a tree carries the wrapped id. Admin channel
            // roots (channel_x_) and shared personal folders are visible to
            // everyone and keep their studios. Direct children only, because
            // AncestorIds also reached videos of public channels (the first
            // test cleared 150 instead of 50 videos and deleted a public studio).
            var own = folders.Where(folder => folder.ExternalId?.StartsWith(Prefix, StringComparison.Ordinal) == true
                    && YouTubePersonalCatalog.TryParse(folder.ExternalId, out _, out var inner)
                    && inner.StartsWith("own_", StringComparison.Ordinal))
                .Select(folder => folder.InternalId).ToHashSet();
            if (own.Count == 0) return 0;
            var videos = library.GetItemList(new InternalItemsQuery
            {
                ParentIds = own.ToArray(), IsFolder = false, Recursive = false,
                GroupByPresentationUniqueKey = false, EnableTotalRecordCount = false
            }, cancellation).Where(video => own.Contains(video.ParentId)).ToArray();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int cleared = 0;
            foreach (var video in videos)
            {
                cancellation.ThrowIfCancellationRequested();
                if (video.Studios == null || video.Studios.Length == 0) continue;
                foreach (var name in video.Studios) if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
                video.Studios = Array.Empty<string>();
                library.UpdateItem(video, video.GetParent(), ItemUpdateType.MetadataEdit);
                cleared++;
            }
            int removed = RemoveUnusedStudios(library, names, cancellation);
            if (cleared > 0 || removed > 0)
                YouTubeChannel.LogPublic("[YT] Personal studio names removed from " + cleared + " videos; " + removed + " unused studio entries deleted.");
            return cleared;
        }

        internal static int RemoveUnusedStudios(ILibraryManager library, IEnumerable<string> names, CancellationToken cancellation)
        {
            int removed = 0;
            foreach (var name in names)
            {
                cancellation.ThrowIfCancellationRequested();
                var studios = library.GetItemList(new InternalItemsQuery
                    { IncludeItemTypes = new[] { "Studio" }, Name = name, EnableTotalRecordCount = false }, cancellation);
                foreach (var studio in studios)
                {
                    if (!string.Equals(studio.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                    var users = library.GetItemList(new InternalItemsQuery
                    {
                        StudioIds = new[] { studio.InternalId }, Recursive = true, Limit = 1,
                        GroupByPresentationUniqueKey = false, EnableTotalRecordCount = false
                    }, cancellation);
                    if (users.Length > 0) continue;
                    // By id, so only the database entry goes. DeleteItem also
                    // deletes the studio's metadata folder, and for a name of
                    // dots or question marks that is the folder of all studios.
                    library.DeleteItems(new[] { studio.InternalId });
                    removed++;
                }
            }
            return removed;
        }

        private static readonly MethodInfo ShallowCopy = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!;
        private static BaseItem RequestItem(BaseItem item)
        {
            var state = _state;
            if (state == null || item == null) return item!;
            var channel = state.ChannelId();
            var cursor = item;
            var seen = new HashSet<long>();
            while (cursor != null && cursor.InternalId != channel && seen.Add(cursor.InternalId))
                cursor = cursor.ParentId > 0 ? state.Lookup(cursor.ParentId, null) : null;
            if (channel <= 0 || cursor?.InternalId != channel) return item;
            // Counts on cached BaseItem instances carry no UserId. The native
            // DTO service must recompute them on a request-local instance.
            var copy = (BaseItem)ShallowCopy.Invoke(item, null)!;
            copy.UserDataSet = false;
            copy.ChildCount = null;
            copy.RecursiveItemCount = null;
            return copy;
        }

        private static bool Allowed(State state, string externalId, long userId)
        {
            // Without all hooks only the administrator's channels are shown,
            // which are the same for everyone.
            if (!IsReady && !externalId.StartsWith("channel_x_", StringComparison.Ordinal)) return false;
            try { return state.Authorize(externalId, userId); }
            catch (Exception error) when (error is not OutOfMemoryException) { return false; }
        }

        private sealed record State(Type LibraryType, Type ViewsType, Type DtoType,
            Func<InternalItemsQuery, IDataContext?, CancellationToken, long[]> Read,
            Func<long, IDataContext?, BaseItem?> Lookup, Func<long> ChannelId, Func<string, long, bool> Authorize)
        {
            // 0 unknown, 1 initially absent, 2 observed/emission scheduled (sticky).
            internal int Presence;
        }
    }
}
