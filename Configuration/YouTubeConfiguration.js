define([
    'baseView',
    'loading',
    'toast',
    'emby-input',
    'emby-button',
    'emby-checkbox'
], function (BaseView, loading, toast) {
    'use strict';

    const pluginId = 'B2C3D4E5-F6A7-4B5C-9D0E-1F2A3B4C5D6E';
    const defaultDonateUrl = 'https://paypal.me/eliasbruno123';
    const googleRemoval = 'Users can no longer sign in with Google. The account folders of signed-in users '
        + 'are deleted from Emby, including watched marks and resume positions.';

    function client() {
        return window.ApiClient || (window.Dashboard && Dashboard.getCurrentApiClient && Dashboard.getCurrentApiClient());
    }

    function field(view, id) {
        return view.querySelector('#' + id);
    }

    function value(view, id) {
        const el = field(view, id);
        return el ? (el.value || '') : '';
    }

    // Stored limits that are not in the list (older XML edits) show the next lower entry.
    function maxHeightOption(height) {
        const steps = [2160, 1440, 1080, 720, 480];
        const stored = parseInt(height, 10) || 1080;
        return String(steps.find(step => step <= stored) || 480);
    }

    function setValue(view, id, val) {
        const el = field(view, id);
        if (el) {
            el.value = val == null ? '' : val;
        }
    }

    function checked(view, id) {
        const el = field(view, id);
        return !!(el && el.checked);
    }

    function setChecked(view, id, val) {
        const el = field(view, id);
        if (el) {
            el.checked = !!val;
        }
    }

    // Checkboxes and selects: what a change sends to the server.
    const choiceFields = {
        chkEnablePersonalApiKeys: on => ({ EnablePersonalApiKeys: on }),
        chkEnablePersonalSubscriptions: on => ({ EnablePersonalSubscriptions: on }),
        selectPersonalChannelVisibility: choice => ({ PersonalChannelVisibility: choice }),
        chkEnableGoogleSignIn: on => ({ EnableGoogleSignIn: on }),
        chkDirectPlayback: on => ({ DirectPlaybackEnabled: on }),
        // One limit for the source and the H.264 output (the server keeps both).
        selectDirectPlaybackMaxHeight: choice => ({
            DirectPlaybackMaxHeight: parseInt(choice, 10),
            DirectPlaybackH264MaxHeight: parseInt(choice, 10)
        }),
        chkNativeTrailers: on => ({ NativeTrailersEnabled: on }),
        chkPresentVideosAsVideos: on => ({ PresentVideosAsVideos: on }),
        chkShowRootFoldersAtTopLevel: on => ({ ShowRootFoldersAtTopLevel: on }),
        chkShowTrending: on => ({ ShowTrending: on }),
        chkShowCategories: on => ({ ShowCategories: on }),
        chkShowMusicGenres: on => ({ ShowMusicGenres: on }),
        // HideShorts is the older name of the same setting and would win.
        chkShowShorts: on => ({ ShowShorts: on, HideShorts: false }),
        selectTrendingRegion: choice => ({ TrendingRegion: choice }),
        selectTrendingCategory: choice => ({ TrendingCategory: choice }),
        selectChannelSortBy: choice => ({ ChannelSortBy: choice }),
        chkShowLikeCount: on => ({ ShowLikeCount: on }),
        chkShowCommentCount: on => ({ ShowCommentCount: on })
    };

    function numberField(key, label, min, max) {
        return {
            key: key,
            label: label,
            parse: Number,
            problem: text => /^\d+$/.test(text) && Number(text) >= min && Number(text) <= max
                ? ''
                : 'Enter a whole number from ' + min + ' to ' + max + '.'
        };
    }

    // Text and number fields are saved when the user leaves them. Emptying one
    // with a removal text costs content or a function, so that needs a confirmation.
    const textFields = {
        txtApiKey: {
            key: 'ApiKey',
            label: 'API key',
            secret: true,
            problem: text => /^[!-~]*$/.test(text) && !/[/:]/.test(text)
                ? ''
                : 'An API key has no spaces or special letters and is not a link.',
            removal: 'Without an API key the plugin cannot read anything from YouTube. '
                + 'The folders and videos in Emby stay as they are and get nothing new.'
        },
        txtGoogleOAuthClientId: {
            key: 'GoogleOAuthClientId',
            label: 'OAuth client ID',
            problem: text => /^([A-Za-z0-9._-]{1,180}\.apps\.googleusercontent\.com)?$/.test(text)
                ? ''
                : 'The OAuth client ID must end in .apps.googleusercontent.com.',
            removal: googleRemoval
        },
        txtGoogleOAuthClientSecret: {
            key: 'GoogleOAuthClientSecret',
            label: 'OAuth client secret',
            secret: true,
            problem: text => /^[!-~]*$/.test(text) ? '' : 'The OAuth client secret has no spaces or special letters.',
            removal: googleRemoval
        },
        numWatchLaterPollMinutes: numberField('WatchLaterPollMinutes', 'Playlist poll interval', 1, 60),
        numMaxChannelVideos: numberField('MaxChannelVideos', 'Max videos per channel or playlist', 1, 150),
        numMaxSearchVideos: numberField('MaxSearchVideos', 'Max videos per search query', 1, 150)
    };

    // Message right below a field, for a value that was not saved.
    function setHint(control, text) {
        const anchor = control.closest('.entryInputRow') || control;
        let hint = anchor.nextElementSibling;
        if (!hint || !hint.classList.contains('fieldHint')) {
            if (!text) {
                return;
            }
            hint = document.createElement('div');
            hint.className = 'fieldDescription fieldHint';
            hint.setAttribute('role', 'alert');
            anchor.after(hint);
        }
        hint.textContent = text || '';
    }

    function setStatus(view, text) {
        setText(view, 'youtubeConfigurationStatus', text);
    }

    function setText(view, id, text) {
        const el = field(view, id);
        if (el) {
            el.textContent = text || '';
        }
    }

    function splitEntries(text) {
        return (text || '')
            .split(/[,\n\r;]+/)
            .map(item => item.trim())
            .filter(item => item.length > 0);
    }

    function uniqueEntries(entries) {
        const seen = new Set();
        const result = [];

        entries.forEach(item => {
            if (!seen.has(item)) {
                seen.add(item);
                result.push(item);
            }
        });

        return result;
    }

    // Setting -> list of this page.
    const entryLists = { SavedItems: 'savedItems', WatchLaterPlaylist: 'watchLaterItems' };

    // YouTube ignores upper and lower case in handles, but not in IDs.
    function hasEntry(entries, item) {
        return entries.some(entry => entry === item
            || item.charAt(0) === '@' && entry.toLowerCase() === item.toLowerCase());
    }

    // Applies to "current" what changed between "before" and "after".
    function mergeEntries(before, after, current) {
        const kept = current.filter(item => after.indexOf(item) !== -1 || before.indexOf(item) === -1);
        return uniqueEntries(kept.concat(after.filter(item => before.indexOf(item) === -1)));
    }

    function setConfigurationControlsDisabled(view, disabled) {
        const form = view.querySelector('.youtubeConfigurationForm');
        if (!form) {
            return;
        }
        form.querySelectorAll('input, select, textarea, button').forEach(control => {
            control.disabled = !!disabled;
        });
    }

    function formatNumber(n) {
        const value = Number(n) || 0;
        try { return value.toLocaleString(); }
        catch (e) { return String(value); }
    }

    function formatResetCountdown(seconds) {
        const total = Math.max(0, Math.floor(Number(seconds) || 0));
        if (total <= 0) return 'now';
        const h = Math.floor(total / 3600);
        const m = Math.floor((total % 3600) / 60);
        if (h >= 1) return h + 'h ' + m + 'm';
        return m + 'm';
    }

    function renderQuotaBucket(view, prefix, usedValue, limitValue, lifetimeValue, unit) {
        const used = Number(usedValue) || 0;
        const limit = Number(limitValue) || 1;
        const lifetime = Number(lifetimeValue) || 0;
        const pct = limit > 0 ? Math.min(100, Math.max(0, (used / limit) * 100)) : 0;

        setText(view, prefix + 'Number', formatNumber(used));
        setText(view, prefix + 'Total', formatNumber(limit));
        setText(view, prefix + 'Percent', pct.toFixed(1) + '%');
        setText(view, prefix + 'Lifetime', 'Locally tracked: ' + formatNumber(lifetime) + ' ' + unit);

        const bar = field(view, prefix + 'Bar');
        const fill = field(view, prefix + 'BarFill');
        if (fill) fill.style.width = pct.toFixed(2) + '%';
        if (bar) {
            bar.classList.remove('warn', 'danger');
            if (pct >= 90) bar.classList.add('danger');
            else if (pct >= 70) bar.classList.add('warn');
        }
    }

    function renderQuota(view, config) {
        renderQuotaBucket(
            view,
            'quotaSearch',
            config.QuotaSearchCallsToday,
            config.QuotaSearchDailyLimit || 100,
            config.QuotaTotalSearchCalls,
            'calls');
        renderQuotaBucket(
            view,
            'quotaOther',
            config.QuotaOtherUnitsToday,
            config.QuotaOtherDailyLimit || 10000,
            config.QuotaTotalOtherUnits,
            'units');

        const resetSec = Number(config.QuotaResetSeconds) || 0;
        const reset = field(view, 'quotaReset');
        if (reset) {
            reset.textContent = '⏱ Reset in ' + formatResetCountdown(resetSec);
            reset.classList.toggle('quotaResetWarn', resetSec > 0 && resetSec < 1800);
        }
    }

    // Same rules as YouTubeChannel.State.cs. Only the shape of a whole ID counts:
    // "WLAN", "OLED TV" and "PLC" start like an ID but are search words.
    function classifySavedItem(item) {
        const looksLikeId = /^[A-Za-z0-9_-]{18,}$/.test(item);
        if (item.charAt(0) === '@') {
            return item.length > 1 && !/\s/.test(item) ? 'Handle' : 'Invalid ID';
        }
        if (looksLikeId && item.indexOf('UC') === 0) {
            return item.length === 24 ? 'Channel' : 'Invalid ID';
        }
        if (item === 'WL' || looksLikeId && item.indexOf('WL') === 0) {
            return 'Private / unsupported';
        }
        return looksLikeId && /^(PL|UU|OL)/.test(item) ? 'Playlist' : 'Search';
    }

    function classifyAutoPlaylistItem(item) {
        const kind = classifySavedItem(item);
        return kind === 'Playlist' || kind === 'Private / unsupported' ? kind : 'Invalid ID';
    }

    // Turns a pasted link into the @handle or ID in it. As it is, a link would
    // become a search for its own text and use up the few search calls a day.
    function readEntry(text) {
        const link = /^(https?:\/\/|([a-z0-9-]+\.)*(youtube\.com|youtu\.be)(\/|$))/i.test(text);
        if (!link) {
            // "@name/videos" or "PL…&index=2" copied out of a link.
            return { item: text.replace(/^(@[^\s/?#&]+|(?:PL|UU|OL|UC)[A-Za-z0-9_-]{16,})[/?#&].*$/, '$1') };
        }

        let url, path;
        try {
            url = new URL(/^https?:/i.test(text) ? text : 'https://' + text);
            path = decodeURIComponent(url.pathname).split('/').filter(part => part);
        } catch (e) {
            return { problem: 'This link is not complete.' };
        }
        if (!/(^|\.)(youtube\.com|youtu\.be)$/i.test(url.hostname)) {
            return { problem: 'This is not a YouTube link.' };
        }

        const list = url.searchParams.get('list');
        if (list) {
            return classifySavedItem(list) === 'Playlist'
                ? { item: list }
                : { problem: 'YouTube shares only public and unlisted playlists with the plugin. Mixes, liked videos and Watch later do not work.' };
        }
        if (path.length && path[0].charAt(0) === '@') {
            return { item: path[0] };
        }
        if (path[0] === 'channel' && path[1] && classifySavedItem(path[1]) === 'Channel') {
            return { item: path[1] };
        }
        if (path[0] === 'c' || path[0] === 'user') {
            return { problem: 'This old kind of channel link contains no handle. Open the channel in YouTube and copy its @handle.' };
        }
        return { problem: 'This link leads to no channel or playlist. Use an @handle, a channel link or a playlist link.' };
    }

    function checkSavedItem(text) {
        const entry = readEntry(text);
        const kind = entry.problem ? '' : classifySavedItem(entry.item);
        return kind === 'Invalid ID' || kind === 'Private / unsupported'
            ? { problem: 'Private or malformed YouTube IDs were not added.' }
            : entry;
    }

    function checkAutoPlaylistItem(text) {
        const entry = readEntry(text);
        return entry.problem || classifyAutoPlaylistItem(entry.item) === 'Playlist'
            ? entry
            : { problem: 'Only public or unlisted PL, UU or OL playlist IDs can be auto-refreshed.' };
    }

    function setDonateButton(view) {
        const button = field(view, 'btnDonate');
        if (button) {
            button.href = defaultDonateUrl;
        }
    }

    function pluginUrl(path) {
        const apiClient = client();
        if (apiClient && apiClient.getUrl) {
            return apiClient.getUrl(path);
        }

        return path.charAt(0) === '/' ? path : '/' + path;
    }

    function setGuideImages(view) {
        const images = view.querySelectorAll('[data-guide-image]');
        images.forEach(img => {
            const name = img.getAttribute('data-guide-image');
            if (name && !img.getAttribute('src')) {
                img.src = pluginUrl('YouTubePlugin/GuideImage/' + encodeURIComponent(name));
            }
        });
    }

    function populateTrendingRegions(view, regionResult, selectedValue) {
        const select = field(view, 'selectTrendingRegion');
        if (!select) {
            return;
        }

        const selected = String(selectedValue || '').trim().toUpperCase();
        const lookupSucceeded = !!(regionResult && regionResult.LookupSucceeded);
        const regions = (regionResult && regionResult.Regions) || [];
        select.innerHTML = '';

        const defaultOption = document.createElement('option');
        defaultOption.value = '';
        defaultOption.textContent = 'YouTube default';
        select.appendChild(defaultOption);

        const normalized = Array.isArray(regions) ? regions : [];
        normalized.forEach(region => {
            const option = document.createElement('option');
            option.value = region.Code;
            option.textContent = region.Name + ' (' + region.Code + ')';
            select.appendChild(option);
        });

        // The server falls back to the default for a region YouTube does not
        // know. Opening this page must not change the stored value.
        if (selected && !normalized.some(region => region.Code === selected)) {
            const savedOption = document.createElement('option');
            savedOption.value = selected;
            savedOption.textContent = lookupSucceeded
                ? selected + ' (not supported by YouTube, default is used)'
                : 'Saved value (' + selected + ')';
            select.appendChild(savedOption);
        }
        select.value = selected;
    }

    function fetchTrendingRegions(apiClient) {
        if (!apiClient || typeof apiClient.ajax !== 'function') {
            return Promise.resolve({ LookupSucceeded: false, Regions: [] });
        }

        return apiClient.ajax({
            type: 'GET',
            url: apiClient.getUrl('YouTubePlugin/Regions'),
            dataType: 'json'
        }).then(payload => {
            if (typeof payload === 'string') {
                try { payload = JSON.parse(payload); }
                catch (e) { return { LookupSucceeded: false, Regions: [] }; }
            }

            const source = (payload && (payload.Regions || payload.regions)) || [];
            if (!Array.isArray(source)) {
                return { LookupSucceeded: false, Regions: [] };
            }
            const seen = new Set();
            const regions = source.map(region => ({
                Code: String((region && (region.Code || region.code)) || '').trim().toUpperCase(),
                Name: String((region && (region.Name || region.name)) || '').trim()
            })).filter(region => {
                if (!/^[A-Z]{2}$/.test(region.Code) || !region.Name || seen.has(region.Code)) {
                    return false;
                }
                seen.add(region.Code);
                return true;
            }).sort((a, b) => a.Name.localeCompare(b.Name));
            return {
                LookupSucceeded: !!(payload && (payload.LookupSucceeded || payload.lookupSucceeded))
                    && regions.length > 0,
                Regions: regions
            };
        }).catch(error => {
            console.log('[YT] Supported-region lookup failed:', error);
            return { LookupSucceeded: false, Regions: [] };
        });
    }

    function bindTabNavigation(view) {
        const navButtons = view.querySelectorAll('.nav-button');
        const pages = {
            settingsPage: field(view, 'settingsPage'),
            setupGuidePage: field(view, 'setupGuidePage')
        };

        navButtons.forEach(button => {
            button.addEventListener('click', e => {
                e.preventDefault();
                const target = button.getAttribute('data-target');

                navButtons.forEach(item => item.classList.remove('ui-btn-active'));
                button.classList.add('ui-btn-active');

                Object.keys(pages).forEach(key => {
                    if (pages[key]) {
                        pages[key].classList.toggle('hide', key !== target);
                    }
                });

                if (target === 'setupGuidePage') {
                    setGuideImages(view);
                }
            });
        });
    }

    function showToast(type, text) {
        if (typeof toast === 'function') {
            toast({ type: type, text: text });
        }
    }

    // Update notice and one-click update. The server checks GitHub (see
    // YouTubePluginUpdater.cs), so the page only asks the plugin.
    function requestUpdateStatus(apiClient, refresh) {
        return apiClient.ajax({
            type: 'GET',
            url: apiClient.getUrl('YouTubePlugin/Update/Status', refresh ? { Refresh: true } : {}),
            dataType: 'json'
        });
    }

    // deletes: Cancel comes first and the other button is not highlighted.
    function askConfirmation(text, title, primaryText, deletes) {
        return new Promise(resolve => {
            try {
                require(['confirm'], confirm => {
                    const options = { text: text, title: title, confirmText: primaryText };
                    if (deletes) options.primary = 'cancel';
                    Promise.resolve(confirm(options))
                        .then(() => resolve(true), () => resolve(false));
                }, () => resolve(window.confirm(text)));
            } catch (e) {
                resolve(window.confirm(text));
            }
        });
    }

    function requestRestartStatus(apiClient) {
        return apiClient.ajax({
            type: 'GET',
            url: apiClient.getUrl('YouTubePlugin/Update/RestartStatus', { CheckAt: Date.now() }),
            dataType: 'json'
        });
    }

    function restartBlockReason(status, expectedVersion) {
        if (!status || status.PendingRestartVersion !== expectedVersion || status.CanSelfRestart !== true) {
            return 'The pending update or restart capability could not be verified. Reload the page before trying again.';
        }
        if (!Number.isInteger(status.ActivePlaybacks) || status.ActivePlaybacks < 0) {
            return 'Active playback could not be checked. No restart was requested.';
        }
        if (status.ActivePlaybacks > 0) {
            return status.ActivePlaybacks + (status.ActivePlaybacks === 1 ? ' playback is' : ' playbacks are')
                + ' active. Wait for them to finish before restarting the Emby server.';
        }
        return '';
    }

    function renderUpdateStatus(view, apiClient, status) {
        const card = view.querySelector('#ytUpdateCard');
        const title = view.querySelector('#ytUpdateTitle');
        const text = view.querySelector('#ytUpdateText');
        const message = view.querySelector('#ytUpdateMessage');
        const installButton = view.querySelector('#btnInstallUpdate');
        const restartButton = view.querySelector('#btnRestartServer');
        const checkButton = view.querySelector('#btnCheckUpdate');
        const releaseLink = view.querySelector('#ytUpdateReleaseLink');
        const badgeEl = view.querySelector('#ytUpdateBadge');
        const versionEl = view.querySelector('#ytPluginVersion');
        if (!card || !status || !checkButton) return;

        if (versionEl && status.InstalledVersion) versionEl.textContent = status.InstalledVersion;
        if (releaseLink && status.ReleaseUrl) releaseLink.href = status.ReleaseUrl;

        const pending = status.PendingRestartVersion;
        const checkFailed = !!status.Error || !status.LatestVersion;
        const checked = status.CheckedAt ? new Date(status.CheckedAt) : null;
        const checkedNote = checked && !Number.isNaN(checked.getTime())
            ? ' Last successful check: ' + checked.toLocaleString() + '.' : '';
        let badgeText = '';
        card.style.display = '';
        installButton.style.display = 'none';
        restartButton.style.display = 'none';
        checkButton.style.display = '';
        checkButton.querySelector('span').textContent = checkFailed ? 'Retry update check' : 'Check for updates';
        if (message) message.textContent = status.Error || '';

        if (pending) {
            title.textContent = 'Restart Emby to finish the update';
            text.textContent = 'Version ' + pending + ' is installed. Emby loads it after the next restart. Your settings are kept. Restarting affects the entire server, not just YouTube.';
            const playing = status.ActivePlaybacks;
            if (!Number.isInteger(playing) || playing < 0) text.textContent += ' Active playback is unknown; it must be checked before restarting.';
            else if (playing > 0) text.textContent += ' Active playback was reported; a fresh check is required.';
            restartButton.style.display = status.CanSelfRestart === true ? '' : 'none';
            if (status.CanSelfRestart !== true) text.textContent += ' Restart Emby Server manually when it is safe.';
            badgeText = 'Restart needed';
        } else if (checkFailed) {
            title.textContent = 'Update status unavailable';
            text.textContent = 'The latest release could not be verified. No update will be installed until a check succeeds.' + checkedNote;
            badgeText = 'Update check failed';
        } else if (status.UpdateAvailable) {
            title.textContent = 'Update available: ' + status.LatestVersion;
            text.textContent = 'Installed: ' + status.InstalledVersion + '. '
                + (status.CanInstall === true
                    ? 'Install downloads the new version from GitHub, checks it and replaces the plugin file. Emby needs a restart afterwards.'
                    : (status.InstallBlockedReason || 'Update by hand.')) + checkedNote;
            installButton.style.display = status.CanInstall === true ? '' : 'none';
            badgeText = 'Update available: ' + status.LatestVersion;
        } else {
            title.textContent = 'Plugin is up to date';
            text.textContent = 'Installed: ' + status.InstalledVersion + '.' + checkedNote;
        }

        if (badgeEl) {
            badgeEl.textContent = badgeText;
            badgeEl.style.display = badgeText ? 'inline-block' : 'none';
            badgeEl.onclick = e => { e.preventDefault(); card.scrollIntoView({ behavior: 'smooth', block: 'center' }); };
        }

        let busy = false;
        const setBusy = value => {
            busy = value;
            [checkButton, installButton, restartButton].forEach(button => { button.disabled = value; });
        };
        checkButton.onclick = async () => {
            if (busy) return;
            setBusy(true);
            if (message) message.textContent = 'Checking for updates…';
            try {
                const next = await requestUpdateStatus(apiClient, true);
                renderUpdateStatus(view, apiClient, next || { InstalledVersion: status.InstalledVersion, Error: 'The server returned no update status.' });
            } catch (err) {
                renderUpdateStatus(view, apiClient, { InstalledVersion: status.InstalledVersion, Error: 'The update status could not be read. Try again.' });
            } finally { setBusy(false); }
        };

        installButton.onclick = async () => {
            if (busy || pending || checkFailed || status.CanInstall !== true || !status.UpdateAvailable) return;
            setBusy(true);
            if (message) message.textContent = 'Downloading and checking ' + status.LatestVersion + ' …';
            loading.show();
            try {
                const result = await apiClient.ajax({ type: 'POST', url: apiClient.getUrl('YouTubePlugin/Update/Install'), dataType: 'json' });
                renderUpdateStatus(view, apiClient, result || { InstalledVersion: status.InstalledVersion, Error: 'No update result was returned. Check the current status before trying again.' });
            } catch (err) {
                renderUpdateStatus(view, apiClient, { InstalledVersion: status.InstalledVersion, Error: 'The update result could not be read. Check the current status before trying again.' });
            } finally { loading.hide(); setBusy(false); }
        };

        restartButton.onclick = async () => {
            if (busy || !pending || status.CanSelfRestart !== true) return;
            setBusy(true);
            let restarted = false;
            try {
                if (message) message.textContent = 'Checking active playback on the entire Emby server…';
                const first = await requestRestartStatus(apiClient);
                const reason = restartBlockReason(first, pending);
                if (reason) { if (message) message.textContent = reason; return; }
                const ok = await askConfirmation('No active playback was detected. Restart the entire Emby Server now? All connected clients and background tasks may be interrupted.', 'Restart Emby', 'Restart');
                if (!ok) { if (message) message.textContent = 'Restart cancelled.'; return; }
                // The user may leave the confirmation open; recheck immediately before the existing admin restart endpoint.
                const final = await requestRestartStatus(apiClient);
                const finalReason = restartBlockReason(final, pending);
                if (finalReason) { if (message) message.textContent = finalReason; return; }
                if (view.isConnected === false) return;
                const restart = typeof apiClient.restartServer === 'function'
                    ? apiClient.restartServer()
                    : apiClient.ajax({ type: 'POST', url: apiClient.getUrl('System/Restart') });
                await Promise.resolve(restart);
                restarted = true;
                if (message) message.textContent = 'Emby is restarting. Reload this page in a minute.';
            } catch (err) {
                if (message) message.textContent = 'Playback could not be verified or Emby could not be restarted. Check the server status before trying again.';
            } finally { if (!restarted) setBusy(false); }
        };
    }

    function renderPluginCredits(view, apiClient) {
        const versionEl = view.querySelector('#ytPluginVersion');
        if (!versionEl || !apiClient || typeof apiClient.ajax !== 'function') return;

        requestUpdateStatus(apiClient, false).then(
            status => renderUpdateStatus(view, apiClient, status || { Error: 'The server returned no update status.' }),
            () => {
                if (versionEl.textContent === '…') versionEl.textContent = 'unknown';
                renderUpdateStatus(view, apiClient, { Error: 'The update status could not be read. Try again.' });
            });
    }

    return class extends BaseView {
        constructor(view, params) {
            super(view, params);
            this.config = {};
            this.savedItems = [];
            this.watchLaterItems = [];
            // The two lists as the server last returned them.
            this._storedLists = { SavedItems: [], WatchLaterPlaylist: [] };
            // Entries sent since then without an answer: stored or not.
            this._unsureLists = {};
            // Text fields the user typed in and has not finished yet.
            this._openFields = new Set();
            // Changes that wait for the next save, and those on their way.
            this._edits = {};
            this._sending = null;
            this._saveAgain = false;
            this._loadRevision = 0;
            this._hasLoadedConfiguration = false;
            this._regionResult = { LookupSucceeded: false, Regions: [] };
            this._regionLookupRevision = 0;
            this._regionLookupApiKey = '';
        }

        onResume(options) {
            super.onResume(options);
            populateTrendingRegions(
                this.view,
                this._regionResult,
                value(this.view, 'selectTrendingRegion'));
            this.bindEventListeners(this.view);
            document.addEventListener('visibilitychange', this._onTabHidden);
            window.addEventListener('pagehide', this._onTabClosed);
            this.loadData(this.view);
        }

        onPause(options) {
            document.removeEventListener('visibilitychange', this._onTabHidden);
            window.removeEventListener('pagehide', this._onTabClosed);
            this.finishOpenFields(this.view);
            this.saveData(this.view);
            super.onPause(options);
        }

        bindEventListeners(view) {
            if (view.youtubeConfigurationBound) {
                return;
            }

            view.youtubeConfigurationBound = true;
            bindTabNavigation(view);

            this._onTabHidden = () => {
                if (document.visibilityState !== 'hidden') {
                    return;
                }
                // Mobile browsers may drop a hidden tab without another event.
                // A key is left alone: people switch tabs to copy it.
                this._openFields.forEach(id => {
                    if (!textFields[id].secret && value(view, id).trim()) {
                        this.finishField(view, id);
                    }
                });
                this.saveData(view);
            };
            this._onTabClosed = () => {
                this.finishOpenFields(view);
                this.saveOnClose(view);
            };

            const form = view.querySelector('.youtubeConfigurationForm');
            if (form) {
                form.addEventListener('submit', (e) => {
                    e.preventDefault();
                    return false;
                });
                // Auto-save: there is no Save button. Checkboxes and selects are
                // saved right away (debounced via scheduleAutoSave), text fields
                // when the user leaves them or presses Enter. A half-typed key or
                // number would delete videos and their watched marks.
                form.addEventListener('change', e => {
                    const choice = choiceFields[e.target.id];
                    if (choice) {
                        this.queueEdits(view, choice(e.target.type === 'checkbox' ? e.target.checked : e.target.value));
                    }
                });
                form.addEventListener('input', e => {
                    // Password managers fill fields without the focus. That is
                    // never an edit of the user.
                    if (e.target !== document.activeElement) {
                        return;
                    }
                    setHint(e.target, '');
                    if (textFields[e.target.id]) {
                        this._openFields.add(e.target.id);
                    }
                });
                form.addEventListener('focusout', e => {
                    if (!textFields[e.target.id]) {
                        return;
                    }
                    // A hint or dialog right now would move the target of the click
                    // that took the focus. The field keeps the focus in the document
                    // when only the window or browser tab changes.
                    setTimeout(() => {
                        if (document.activeElement !== e.target) {
                            this.finishField(view, e.target.id);
                        }
                    }, 250);
                });
                form.addEventListener('keydown', e => {
                    if (e.key === 'Enter' && textFields[e.target.id]) {
                        e.preventDefault();
                        this.finishField(view, e.target.id);
                    }
                });
            }

            this.bindEntryControls(
                view,
                'txtSavedItemEntry',
                'btnAddSavedItem',
                'savedItemsList',
                () => this.savedItems,
                value => { this.savedItems = value; },
                item => classifySavedItem(item),
                checkSavedItem);

            this.bindEntryControls(
                view,
                'txtWatchLaterEntry',
                'btnAddWatchLaterItem',
                'watchLaterItemsList',
                () => this.watchLaterItems,
                value => { this.watchLaterItems = value; },
                item => classifyAutoPlaylistItem(item),
                checkAutoPlaylistItem);
        }

        bindEntryControls(view, inputId, buttonId, listId, getItems, setItems, classify, check) {
            const input = field(view, inputId);
            const button = field(view, buttonId);
            const add = () => {
                const newItems = splitEntries(value(view, inputId));
                if (newItems.length === 0) {
                    return;
                }

                const items = getItems().slice();
                const refused = [];
                let problem = '';
                newItems.forEach(text => {
                    const entry = check(text);
                    if (entry.problem) {
                        refused.push(text);
                        problem = entry.problem;
                    } else if (!hasEntry(items, entry.item)) {
                        items.push(entry.item);
                    }
                });
                setItems(items);
                setValue(view, inputId, refused.join(', '));
                setHint(input, problem);
                this.renderEntryList(view, listId, getItems, setItems, classify);
                this.syncEntryFields(view);
                this.scheduleAutoSave(view);
            };

            if (button) {
                button.addEventListener('click', add);
            }

            if (input) {
                input.addEventListener('keydown', e => {
                    if (e.key === 'Enter') {
                        e.preventDefault();
                        add();
                    }
                });
                // A single-line field turns pasted line breaks into spaces.
                input.addEventListener('paste', e => {
                    const text = e.clipboardData ? e.clipboardData.getData('text/plain').trim() : '';
                    if (/[\n\r]/.test(text)) {
                        e.preventDefault();
                        input.setRangeText(splitEntries(text).join(', '), input.selectionStart, input.selectionEnd, 'end');
                    }
                });
            }
        }

        renderEntryList(view, listId, getItems, setItems, classify) {
            const list = field(view, listId);
            if (!list) {
                return;
            }

            list.innerHTML = '';
            const items = getItems();

            if (items.length === 0) {
                const empty = document.createElement('div');
                empty.className = 'fieldDescription emptyListNote';
                empty.textContent = 'No entries added yet.';
                list.appendChild(empty);
                return;
            }

            const header = document.createElement('div');
            header.className = 'fieldDescription';
            header.style.width = '100%';
            header.style.marginTop = '0';
            header.innerHTML = items.length + ' entr' + (items.length === 1 ? 'y' : 'ies');
            list.appendChild(header);

            items.forEach(item => {
                const chip = document.createElement('div');
                chip.className = 'itemChip';

                const text = document.createElement('span');
                text.className = 'itemChipText';
                text.textContent = item;
                chip.appendChild(text);

                const badge = document.createElement('span');
                badge.className = 'entryBadge';
                badge.textContent = classify(item);
                chip.appendChild(badge);

                const remove = document.createElement('button');
                remove.type = 'button';
                remove.className = 'removeEntryButton';
                remove.title = 'Remove "' + item + '"';
                remove.setAttribute('aria-label', 'Remove ' + item);
                remove.textContent = '×';
                remove.addEventListener('click', () => {
                    askConfirmation(
                        'Remove "' + item + '"? Its folder and videos are deleted from Emby. '
                            + 'Watched marks and resume positions are lost, even if you add it again.',
                        'Remove entry',
                        'Remove',
                        true).then(ok => {
                        if (!ok) {
                            return;
                        }
                        setItems(getItems().filter(existing => existing !== item));
                        this.renderEntryList(view, listId, getItems, setItems, classify);
                        this.syncEntryFields(view);
                        this.scheduleAutoSave(view);
                    });
                });
                chip.appendChild(remove);

                list.appendChild(chip);
            });
        }

        syncEntryFields(view) {
            setValue(view, 'txtSavedItems', this.savedItems.join(', '));
            setValue(view, 'txtWatchLaterPlaylist', this.watchLaterItems.join(', '));
        }

        renderAllEntryLists(view) {
            this.renderEntryList(
                view,
                'savedItemsList',
                () => this.savedItems,
                value => { this.savedItems = value; },
                item => classifySavedItem(item));

            this.renderEntryList(
                view,
                'watchLaterItemsList',
                () => this.watchLaterItems,
                value => { this.watchLaterItems = value; },
                item => classifyAutoPlaylistItem(item));
        }

        refreshTrendingRegions(view, apiClient, loadRevision, apiKeyAtRequest) {
            const lookupRevision = ++this._regionLookupRevision;
            const selectedBeforeLookup = value(view, 'selectTrendingRegion');
            this._regionLookupApiKey = String(apiKeyAtRequest || '').trim();

            return fetchTrendingRegions(apiClient).then(regionResult => {
                if (lookupRevision !== this._regionLookupRevision
                    || (loadRevision != null && loadRevision !== this._loadRevision)
                    || value(view, 'selectTrendingRegion') !== selectedBeforeLookup) {
                    return;
                }

                if (regionResult.LookupSucceeded) {
                    this._regionResult = regionResult;
                }

                // A transient refresh failure must not discard a previously
                // validated region list from this page instance.
                const displayResult = regionResult.LookupSucceeded
                    ? regionResult
                    : this._regionResult;
                populateTrendingRegions(view, displayResult, selectedBeforeLookup);
            });
        }

        loadData(view) {
            this._autoSaveReady = false;
            setConfigurationControlsDisabled(view, true);
            const apiClient = client();
            if (!apiClient) {
                setStatus(view, 'Could not find the Emby API client.');
                return;
            }

            // Preserve a debounced edit before reloading, then wait until no
            // save is running. A stale GET must never repaint the form while an
            // older POST is still being committed.
            this.saveData(view);
            const loadRevision = ++this._loadRevision;
            const requestWhenIdle = () => {
                if (loadRevision !== this._loadRevision) {
                    return;
                }
                if (this._sending) {
                    setTimeout(requestWhenIdle, 100);
                    return;
                }

                loading.show();
                apiClient.getPluginConfiguration(pluginId).then(loadedConfig => {
                    if (loadRevision !== this._loadRevision) {
                        loading.hide();
                        return;
                    }
                    if (this._sending) {
                        loading.hide();
                        setTimeout(requestWhenIdle, 100);
                        return;
                    }
                    this.config = loadedConfig || {};
                    const config = this.config;
                    // The form now shows what is stored, so nothing is open.
                    this._edits = {};
                    this._openFields.clear();

                    setValue(view, 'txtApiKey', config.ApiKey);
                    setChecked(view, 'chkEnablePersonalApiKeys', config.EnablePersonalApiKeys === true);
                    setChecked(view, 'chkEnablePersonalSubscriptions', config.EnablePersonalSubscriptions === true);
                    setValue(view, 'selectPersonalChannelVisibility', config.PersonalChannelVisibility === 'Shared' ? 'Shared' : 'OwnUser');
                    setChecked(view, 'chkEnableGoogleSignIn', config.EnableGoogleSignIn === true);
                    setValue(view, 'txtGoogleOAuthClientId', config.GoogleOAuthClientId);
                    setValue(view, 'txtGoogleOAuthClientSecret', config.GoogleOAuthClientSecret);
                    this.savedItems = uniqueEntries(splitEntries(config.SavedItems));
                    this.watchLaterItems = uniqueEntries(splitEntries(config.WatchLaterPlaylist));
                    this._storedLists = { SavedItems: this.savedItems, WatchLaterPlaylist: this.watchLaterItems };
                    this._unsureLists = {};
                    this.syncEntryFields(view);
                    this.renderAllEntryLists(view);
                    setChecked(view, 'chkShowRootFoldersAtTopLevel', !!config.ShowRootFoldersAtTopLevel);
                    setChecked(view, 'chkShowTrending', config.ShowTrending !== false);
                    setChecked(view, 'chkShowCategories', config.ShowCategories !== false);
                    setChecked(view, 'chkShowMusicGenres', config.ShowMusicGenres === true);
                    setChecked(view, 'chkShowShorts', config.HideShorts === true ? false : config.ShowShorts !== false);
                    populateTrendingRegions(view, this._regionResult, config.TrendingRegion);
                    setValue(view, 'selectTrendingCategory', config.TrendingCategory === '0' ? '' : (config.TrendingCategory || ''));
                    setChecked(view, 'chkShowLikeCount', config.ShowLikeCount !== false);
                    setChecked(view, 'chkShowCommentCount', !!config.ShowCommentCount);
                    setValue(view, 'selectChannelSortBy', config.ChannelSortBy || 'date');
                    setValue(view, 'numMaxChannelVideos', config.MaxChannelVideos || 50);
                    setValue(view, 'numMaxSearchVideos', config.MaxSearchVideos || 50);
                    setValue(view, 'numWatchLaterPollMinutes', config.WatchLaterPollMinutes || 3);
                    setChecked(view, 'chkDirectPlayback', config.DirectPlaybackEnabled !== false);
                    setValue(view, 'selectDirectPlaybackMaxHeight', maxHeightOption(config.DirectPlaybackMaxHeight));
                    setChecked(view, 'chkNativeTrailers', config.NativeTrailersEnabled === true);
                    setChecked(view, 'chkPresentVideosAsVideos', config.PresentVideosAsVideos !== false);
                    renderQuota(view, config);
                    setDonateButton(view);
                    setStatus(view, '');
                    loading.hide();
                    renderPluginCredits(view, apiClient);
                    // Initial values are in place; enable auto-save for real edits.
                    this._hasLoadedConfiguration = true;
                    this._autoSaveReady = true;
                    setConfigurationControlsDisabled(view, false);

                    // Region discovery is deliberately independent of the
                    // main config load. A slow or unreachable YouTube API must
                    // never keep the whole settings page disabled.
                    this.refreshTrendingRegions(view, apiClient, loadRevision, config.ApiKey);
                }, error => {
                    if (loadRevision !== this._loadRevision) {
                        loading.hide();
                        return;
                    }
                    loading.hide();
                    console.error('Error loading YouTube configuration:', error);
                    this._autoSaveReady = this._hasLoadedConfiguration;
                    setConfigurationControlsDisabled(view, !this._hasLoadedConfiguration);
                    setStatus(
                        view,
                        this._hasLoadedConfiguration
                            ? 'Could not refresh plugin settings; keeping the last loaded values.'
                            : 'Could not load plugin settings. Reopen this page to retry.');
                    showToast('error', 'Could not load YouTube settings');
                });
            };
            requestWhenIdle();
        }

        // The value the server has or is about to get.
        currentValue(key) {
            const source = [this._edits, this._sending, this.config].find(values => values && values[key] != null);
            return source ? source[key] : '';
        }

        // Checks a field the user typed in and queues its value. closing: the page
        // is on its way out, too late for a hint or a question.
        finishField(view, id, closing) {
            const control = field(view, id);
            const rule = textFields[id];
            if (!control || !this._openFields.has(id)) {
                return;
            }

            const text = control.value.trim();
            const current = this.currentValue(rule.key);
            const problem = rule.problem(text);
            if (problem) {
                if (closing) {
                    this._openFields.delete(id);
                    showToast('error', rule.label + ' not saved. ' + problem);
                } else {
                    setHint(control, 'Not saved. ' + problem + (rule.secret || current === '' ? '' : ' Still saved: ' + current));
                }
                return;
            }

            this._openFields.delete(id);
            const edited = rule.parse ? rule.parse(text) : text;
            if (edited === current) {
                return;
            }
            if (text || !rule.removal) {
                setValue(view, id, edited);
                this.queueEdits(view, { [rule.key]: edited });
                return;
            }
            if (closing) {
                showToast('info', 'The ' + rule.label + ' was kept. Removing it needs a confirmation.');
                return;
            }
            askConfirmation(rule.removal, 'Remove the ' + rule.label + '?', 'Remove', true).then(ok => {
                if (ok) {
                    this.queueEdits(view, { [rule.key]: '' });
                } else {
                    setValue(view, id, current);
                }
            });
        }

        finishOpenFields(view) {
            this._openFields.forEach(id => this.finishField(view, id, true));
        }

        queueEdits(view, values) {
            Object.assign(this._edits, values);
            this.scheduleAutoSave(view);
        }

        // Only what the user changed on this page is sent: an older open tab must
        // not put back the other values. The lists go out with the list they
        // started from, so the server can apply just the difference. While the
        // answer to an earlier save is missing, that list is not known. Then all
        // entries of this page count as added and the others it had as removed.
        takeChanges() {
            const changes = this._edits;
            this._edits = {};
            Object.keys(entryLists).forEach(key => {
                const items = this[entryLists[key]];
                const stored = this._storedLists[key];
                const unsure = this._unsureLists[key];
                if (unsure || items.join() !== stored.join()) {
                    changes[key] = items.join(', ');
                    changes[key + 'Base'] = (unsure
                        ? stored.concat(unsure).filter(item => items.indexOf(item) === -1)
                        : stored).join(', ');
                    this._unsureLists[key] = uniqueEntries((unsure || []).concat(items));
                }
            });
            return changes;
        }

        saveData(view) {
            if (this._autoSaveTimer) {
                clearTimeout(this._autoSaveTimer);
                this._autoSaveTimer = null;
            }
            // One request at a time, so a slow older one cannot overwrite a newer.
            if (this._sending) {
                this._saveAgain = true;
                return;
            }
            const apiClient = client();
            if (!apiClient) {
                setStatus(view, 'Could not find the Emby API client.');
                return;
            }
            const unsureBefore = Object.assign({}, this._unsureLists);
            const changes = this.takeChanges();
            if (Object.keys(changes).length === 0) {
                return;
            }

            this._sending = changes;
            setStatus(view, 'Saving…');
            apiClient.ajax({
                type: 'POST',
                url: apiClient.getUrl('YouTubePlugin/SaveConfiguration'),
                data: JSON.stringify(changes),
                contentType: 'application/json',
                dataType: 'json'
            }).then(result => {
                this.acceptSaved(view, changes, result);
                setStatus(view, 'Saved automatically.');
                if (changes.ApiKey != null && changes.ApiKey !== this._regionLookupApiKey) {
                    this.refreshTrendingRegions(view, apiClient, null, changes.ApiKey);
                }
            }).catch(error => {
                console.error('Error saving YouTube configuration:', error);
                // Kept for the next save, unless the server refused the values:
                // they would make every later save fail as well.
                if (error && error.status === 400) {
                    this._unsureLists = unsureBefore;
                } else {
                    Object.keys(entryLists).forEach(key => {
                        delete changes[key];
                        delete changes[key + 'Base'];
                    });
                    this._edits = Object.assign(changes, this._edits);
                }
                setStatus(view, 'Could not save plugin settings.');
                showToast('error', 'Could not save YouTube settings');
            }).then(() => {
                this._sending = null;
                if (this._saveAgain) {
                    this._saveAgain = false;
                    this.saveData(view);
                }
            });
        }

        acceptSaved(view, changes, result) {
            Object.assign(this.config, changes);
            Object.keys(entryLists).forEach(key => {
                if (changes[key] == null) {
                    return;
                }
                const sent = splitEntries(changes[key]);
                const stored = result && result[key] != null ? splitEntries(result[key]) : sent;
                // Keeps what the user changed while the request was running.
                this[entryLists[key]] = mergeEntries(sent, this[entryLists[key]], stored);
                this._storedLists[key] = stored;
                delete this._unsureLists[key];
                this.syncEntryFields(view);
                this.renderAllEntryLists(view);
            });
        }

        // The browser tab closes or reloads. Only a keepalive request survives
        // that, so it also repeats a save that may be cut off.
        saveOnClose(view) {
            const apiClient = client();
            const changes = Object.assign({}, this._sending, this.takeChanges());
            if (!apiClient || Object.keys(changes).length === 0) {
                return;
            }
            fetch(apiClient.getUrl('YouTubePlugin/SaveConfiguration'), {
                method: 'POST',
                keepalive: true,
                headers: { 'Content-Type': 'application/json', 'X-Emby-Token': apiClient.accessToken() },
                body: JSON.stringify(changes)
            }).catch(error => console.error('Error saving YouTube configuration:', error));
            this.acceptSaved(view, changes);
        }

        scheduleAutoSave(view) {
            // Debounce, so several quick changes become one save and one scan.
            if (!this._autoSaveReady) {
                return;
            }
            if (this._autoSaveTimer) {
                clearTimeout(this._autoSaveTimer);
            }
            this._autoSaveTimer = setTimeout(() => this.saveData(view), 600);
        }
    };
});
