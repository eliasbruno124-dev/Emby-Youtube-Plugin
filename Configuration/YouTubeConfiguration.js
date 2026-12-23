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

    function numberValue(view, id, fallback, min, max) {
        let parsed = parseInt(value(view, id), 10);
        if (Number.isNaN(parsed)) {
            parsed = fallback;
        }
        return Math.min(Math.max(parsed, min), max);
    }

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

    // YouTube ignores upper and lower case in handles, but not in IDs.
    function hasEntry(entries, item) {
        return entries.some(entry => entry === item
            || item.charAt(0) === '@' && entry.toLowerCase() === item.toLowerCase());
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
    // become a search for its own text, which costs 100 units a page.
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
            return false;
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

        const selectedIsSupported = normalized.some(region => region.Code === selected);
        if (selected && !selectedIsSupported && !lookupSucceeded) {
            const savedOption = document.createElement('option');
            savedOption.value = selected;
            savedOption.textContent = 'Saved value (' + selected + ')';
            select.appendChild(savedOption);
        }
        select.value = selectedIsSupported || !lookupSucceeded ? selected : '';
        return !!selected && lookupSucceeded && !selectedIsSupported;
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

    function renderUpdateStatus(view, apiClient, status) {
        const card = view.querySelector('#ytUpdateCard');
        const title = view.querySelector('#ytUpdateTitle');
        const text = view.querySelector('#ytUpdateText');
        const message = view.querySelector('#ytUpdateMessage');
        const installButton = view.querySelector('#btnInstallUpdate');
        const restartButton = view.querySelector('#btnRestartServer');
        const releaseLink = view.querySelector('#ytUpdateReleaseLink');
        const badgeEl = view.querySelector('#ytUpdateBadge');
        const versionEl = view.querySelector('#ytPluginVersion');
        if (!card || !status) return;

        if (versionEl && status.InstalledVersion) versionEl.textContent = status.InstalledVersion;
        if (releaseLink && status.ReleaseUrl) releaseLink.href = status.ReleaseUrl;

        const pending = status.PendingRestartVersion;
        const playing = status.ActivePlaybacks || 0;
        const playingNote = playing > 0
            ? ' ' + playing + (playing === 1 ? ' stream is' : ' streams are') + ' playing right now; a restart stops them.'
            : '';

        if (pending) {
            title.textContent = 'Restart Emby to finish the update';
            text.textContent = 'Version ' + pending + ' is installed. Emby loads it after the next restart. Your settings are kept.' + playingNote;
            installButton.style.display = 'none';
            restartButton.style.display = status.CanSelfRestart ? '' : 'none';
            if (!status.CanSelfRestart) text.textContent += ' Restart Emby Server the way you usually do.';
        } else if (status.UpdateAvailable) {
            title.textContent = 'Update available: ' + status.LatestVersion;
            text.textContent = 'Installed: ' + status.InstalledVersion + '. '
                + (status.CanInstall
                    ? 'Install downloads the new version from GitHub, checks it and replaces the plugin file. Emby needs a restart afterwards.'
                    : (status.InstallBlockedReason || 'Update by hand.'));
            installButton.style.display = status.CanInstall ? '' : 'none';
            restartButton.style.display = 'none';
        } else {
            card.style.display = 'none';
            if (badgeEl) badgeEl.style.display = 'none';
            return;
        }

        card.style.display = '';
        if (message) message.textContent = status.Error || '';
        if (badgeEl) {
            badgeEl.textContent = pending ? 'Restart needed' : 'Update available: ' + status.LatestVersion;
            badgeEl.style.display = 'inline-block';
            badgeEl.onclick = e => { e.preventDefault(); card.scrollIntoView({ behavior: 'smooth', block: 'center' }); };
        }

        installButton.onclick = () => {
            installButton.disabled = true;
            if (message) message.textContent = 'Downloading and checking ' + status.LatestVersion + ' …';
            loading.show();
            apiClient.ajax({
                type: 'POST',
                url: apiClient.getUrl('YouTubePlugin/Update/Install'),
                dataType: 'json'
            }).then(result => {
                loading.hide();
                installButton.disabled = false;
                renderUpdateStatus(view, apiClient, result);
                if (result && result.Error && !result.PendingRestartVersion) {
                    if (message) message.textContent = result.Error;
                } else if (message) {
                    message.textContent = '';
                }
            }, err => {
                loading.hide();
                installButton.disabled = false;
                console.log('[YT] Update install failed', err);
                if (message) message.textContent = 'The update could not be installed. Details are in the Emby server log.';
            });
        };

        restartButton.onclick = () => {
            const question = playing > 0
                ? playing + (playing === 1 ? ' stream is' : ' streams are') + ' playing right now and will stop. Restart Emby Server now?'
                : 'Restart Emby Server now?';
            askConfirmation(question, 'Restart Emby', 'Restart').then(ok => {
                if (!ok) return;
                const restart = typeof apiClient.restartServer === 'function'
                    ? apiClient.restartServer()
                    : apiClient.ajax({ type: 'POST', url: apiClient.getUrl('System/Restart') });
                Promise.resolve(restart).then(() => {
                    if (message) message.textContent = 'Emby is restarting. Reload this page in a minute.';
                    restartButton.disabled = true;
                }, err => {
                    console.log('[YT] Restart failed', err);
                    if (message) message.textContent = 'Emby could not be restarted from here.';
                });
            });
        };
    }

    function renderPluginCredits(view, apiClient) {
        const versionEl = view.querySelector('#ytPluginVersion');
        if (!versionEl || !apiClient || typeof apiClient.ajax !== 'function') return;

        requestUpdateStatus(apiClient, false).then(
            status => renderUpdateStatus(view, apiClient, status),
            err => {
                console.log('[YT] Update status failed', err);
                if (versionEl.textContent === '…') versionEl.textContent = 'unknown';
            });
    }

    return class extends BaseView {
        constructor(view, params) {
            super(view, params);
            this.config = {};
            this.savedItems = [];
            this.watchLaterItems = [];
            this._saveInFlight = false;
            this._pendingSave = null;
            this._saveRevision = 0;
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
            this.loadData(this.view);
        }

        bindEventListeners(view) {
            if (view.youtubeConfigurationBound) {
                return;
            }

            view.youtubeConfigurationBound = true;
            bindTabNavigation(view);

            const form = view.querySelector('.youtubeConfigurationForm');
            if (form) {
                form.addEventListener('submit', (e) => {
                    e.preventDefault();
                    if (this._autoSaveReady) {
                        this.saveData(view);
                    }
                    return false;
                });
                // Auto-save: there is no Save button. Any control change persists
                // immediately (debounced via scheduleAutoSave). Programmatic value
                // changes during loadData don't fire these events, and the
                // _autoSaveReady guard blocks saves until the initial load is done.
                form.addEventListener('change', () => this.scheduleAutoSave(view));
                form.addEventListener('input', (e) => {
                    // The "add entry" boxes aren't persisted config fields —
                    // their text only matters once Add is pressed — so typing
                    // in them must not schedule a save.
                    const id = e.target && e.target.id;
                    if (id === 'txtSavedItemEntry' || id === 'txtWatchLaterEntry') {
                        setHint(e.target, '');
                        return;
                    }
                    this.scheduleAutoSave(view);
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
                const resetUnsupported = populateTrendingRegions(
                    view,
                    displayResult,
                    selectedBeforeLookup);
                if (resetUnsupported) {
                    setStatus(view, 'The saved region is not supported by YouTube and was reset to the default.');
                    this.scheduleAutoSave(view);
                }
            });
        }

        loadData(view) {
            this._autoSaveReady = false;
            setConfigurationControlsDisabled(view, true);
            const apiClient = client();
            if (!apiClient) {
                if (this._autoSaveTimer) {
                    clearTimeout(this._autoSaveTimer);
                    this._autoSaveTimer = null;
                }
                setStatus(view, 'Could not find the Emby API client.');
                return;
            }

            // Preserve a debounced edit before reloading, then wait until the
            // serialized save queue is empty. A stale GET must never repaint
            // the form while an older POST is still being committed.
            if (this._autoSaveTimer) {
                clearTimeout(this._autoSaveTimer);
                this._autoSaveTimer = null;
                this.saveData(view);
            }
            const loadRevision = ++this._loadRevision;
            const requestWhenIdle = () => {
                if (loadRevision !== this._loadRevision) {
                    return;
                }
                if (this._saveInFlight || this._pendingSave) {
                    setTimeout(requestWhenIdle, 100);
                    return;
                }

                const saveRevisionAtRequest = this._saveRevision;
                loading.show();
                apiClient.getPluginConfiguration(pluginId).then(loadedConfig => {
                    if (loadRevision !== this._loadRevision) {
                        loading.hide();
                        return;
                    }
                    if (this._saveInFlight
                        || this._pendingSave
                        || saveRevisionAtRequest !== this._saveRevision) {
                        loading.hide();
                        setTimeout(requestWhenIdle, 100);
                        return;
                    }
                    this.config = loadedConfig || {};
                    const config = this.config;

                    setValue(view, 'txtApiKey', config.ApiKey);
                    setChecked(view, 'chkEnablePersonalApiKeys', config.EnablePersonalApiKeys === true);
                    setChecked(view, 'chkEnablePersonalSubscriptions', config.EnablePersonalSubscriptions === true);
                    setValue(view, 'selectPersonalChannelVisibility', config.PersonalChannelVisibility === 'Shared' ? 'Shared' : 'OwnUser');
                    setChecked(view, 'chkEnableGoogleSignIn', config.EnableGoogleSignIn === true);
                    setValue(view, 'txtGoogleOAuthClientId', config.GoogleOAuthClientId);
                    setValue(view, 'txtGoogleOAuthClientSecret', config.GoogleOAuthClientSecret);
                    this.savedItems = uniqueEntries(splitEntries(config.SavedItems));
                    this.watchLaterItems = uniqueEntries(splitEntries(config.WatchLaterPlaylist));
                    this.syncEntryFields(view);
                    this.renderAllEntryLists(view);
                    setChecked(view, 'chkShowRootFoldersAtTopLevel', !!config.ShowRootFoldersAtTopLevel);
                    setChecked(view, 'chkShowTrending', config.ShowTrending !== false);
                    setChecked(view, 'chkShowCategories', config.ShowCategories !== false);
                    setChecked(view, 'chkShowMusicGenres', config.ShowMusicGenres === true);
                    setChecked(view, 'chkShowShorts', config.HideShorts === true ? false : config.ShowShorts !== false);
                    const resetFromKnownRegions = populateTrendingRegions(
                        view,
                        this._regionResult,
                        config.TrendingRegion);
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

                    if (resetFromKnownRegions) {
                        setStatus(view, 'The saved region is not supported by YouTube and was reset to the default.');
                        this.scheduleAutoSave(view);
                    }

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

        saveData(view) {
            const apiClient = client();
            if (!apiClient) {
                setStatus(view, 'Could not find the Emby API client.');
                return;
            }

            const config = Object.assign({}, this.config || {});
            config.ApiKey = value(view, 'txtApiKey').trim();
            config.EnablePersonalApiKeys = checked(view, 'chkEnablePersonalApiKeys');
            config.EnablePersonalSubscriptions = checked(view, 'chkEnablePersonalSubscriptions');
            config.PersonalChannelVisibility = value(view, 'selectPersonalChannelVisibility') === 'Shared' ? 'Shared' : 'OwnUser';
            config.EnableGoogleSignIn = checked(view, 'chkEnableGoogleSignIn');
            config.GoogleOAuthClientId = value(view, 'txtGoogleOAuthClientId').trim();
            config.GoogleOAuthClientSecret = value(view, 'txtGoogleOAuthClientSecret').trim();
            if (config.GoogleOAuthClientId && !/^[A-Za-z0-9._-]{1,180}\.apps\.googleusercontent\.com$/.test(config.GoogleOAuthClientId)) {
                setStatus(view, 'The OAuth client ID must end in .apps.googleusercontent.com.');
                showToast('error', 'Invalid Google OAuth client ID');
                return;
            }
            this.syncEntryFields(view);
            config.SavedItems = this.savedItems.join(', ');
            config.WatchLaterPlaylist = this.watchLaterItems.join(', ');
            config.ShowRootFoldersAtTopLevel = checked(view, 'chkShowRootFoldersAtTopLevel');
            config.ShowTrending = checked(view, 'chkShowTrending');
            config.ShowCategories = checked(view, 'chkShowCategories');
            config.ShowMusicGenres = checked(view, 'chkShowMusicGenres');
            config.ShowShorts = checked(view, 'chkShowShorts');
            config.HideShorts = false;
            config.TrendingRegion = value(view, 'selectTrendingRegion').trim().toUpperCase();
            config.TrendingCategory = value(view, 'selectTrendingCategory').trim();
            config.ShowLikeCount = checked(view, 'chkShowLikeCount');
            config.ShowCommentCount = checked(view, 'chkShowCommentCount');
            config.ChannelSortBy = value(view, 'selectChannelSortBy') || 'date';
            config.MaxChannelVideos = numberValue(view, 'numMaxChannelVideos', 50, 1, 150);
            config.MaxSearchVideos = numberValue(view, 'numMaxSearchVideos', 50, 1, 150);
            config.WatchLaterPollMinutes = numberValue(view, 'numWatchLaterPollMinutes', 3, 1, 60);
            config.DirectPlaybackEnabled = checked(view, 'chkDirectPlayback');
            // One limit for the source and the H.264 output (the server keeps both).
            config.DirectPlaybackMaxHeight = parseInt(value(view, 'selectDirectPlaybackMaxHeight'), 10) || 1080;
            config.DirectPlaybackH264MaxHeight = config.DirectPlaybackMaxHeight;
            config.NativeTrailersEnabled = checked(view, 'chkNativeTrailers');
            config.PresentVideosAsVideos = checked(view, 'chkPresentVideosAsVideos');
            config.Donate = defaultDonateUrl;
            delete config.YtDlpPath;
            delete config.YtDlpJsRuntimePath;
            delete config.YtDlpAutoUpdateEnabled;
            delete config.ShowRecentlyAdded;
            delete config.ShowLiveFolders;
            delete config.RecentlyAddedPerChannel;
            delete config.QuotaStatus;
            delete config.QuotaUsedToday;
            delete config.QuotaDailyLimit;
            delete config.QuotaResetSeconds;
            delete config.QuotaLifetime;
            delete config.QuotaSearchCallsToday;
            delete config.QuotaSearchDailyLimit;
            delete config.QuotaOtherUnitsToday;
            delete config.QuotaOtherDailyLimit;
            delete config.QuotaTotalSearchCalls;
            delete config.QuotaTotalOtherUnits;
            delete config.ShortsEnabled;

            this._pendingSave = {
                apiClient,
                config,
                revision: ++this._saveRevision,
                view
            };
            this.flushSaveQueue();
        }

        flushSaveQueue() {
            if (this._saveInFlight || !this._pendingSave) {
                return;
            }

            const pending = this._pendingSave;
            this._pendingSave = null;
            this._saveInFlight = true;

            // Save through the plugin's own endpoint. Requests are serialized and
            // edits made while one is in flight collapse into the newest snapshot,
            // so a slow older response can never overwrite newer settings.
            const view = pending.view;
            setStatus(view, 'Saving…');
            pending.apiClient.ajax({
                type: 'POST',
                url: pending.apiClient.getUrl('YouTubePlugin/SaveConfiguration'),
                data: JSON.stringify(pending.config),
                contentType: 'application/json'
            }).then(() => {
                this.config = pending.config;
                setDonateButton(view);
                if (!this._pendingSave && pending.revision === this._saveRevision) {
                    setStatus(view, 'Saved automatically.');
                    const savedApiKey = String(pending.config.ApiKey || '').trim();
                    if (savedApiKey !== this._regionLookupApiKey) {
                        this.refreshTrendingRegions(view, pending.apiClient, null, savedApiKey);
                    }
                }
            }, error => {
                console.error('Error saving YouTube configuration:', error);
                if (!this._pendingSave && pending.revision === this._saveRevision) {
                    setStatus(view, 'Could not save plugin settings.');
                    showToast('error', 'Could not save YouTube settings');
                }
            }).then(() => {
                this._saveInFlight = false;
                this.flushSaveQueue();
            }, error => {
                console.error('Error finalizing YouTube configuration save:', error);
                this._saveInFlight = false;
                this.flushSaveQueue();
            });
        }

        scheduleAutoSave(view) {
            // Debounce so typing in a text field doesn't fire a save per keystroke.
            if (!this._autoSaveReady) {
                return;
            }
            if (this._autoSaveTimer) {
                clearTimeout(this._autoSaveTimer);
            }
            this._autoSaveTimer = setTimeout(() => {
                this._autoSaveTimer = null;
                this.saveData(view);
            }, 600);
        }
    };
});
