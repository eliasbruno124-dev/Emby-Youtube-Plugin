# Repository rules

Rules for anyone changing this repository. Decisions and rejected approaches are in `DECISIONS.md` (newest first). Search it for the topic before changing behaviour instead of reading it end to end.

## Plugin rules

- Target `net6.0`, not `net8.0`: Emby on some systems (macOS) only loads .NET 6 assemblies. Harmony stays embedded. The release artifact is `Emby.YouTubePlugin.dll`.
- Dashboard cache token: player imports in `app.js` get `?ytplugin=<version>&ytpatch=<revision>&ext=.js`, so the URL still ends in `.js`. The token is only set while Emby's code still contains the guard `url.startsWith("./")&&url.endsWith(".js")`. After a deploy, check the served `/web/app.js`; a wrong shape breaks Emby Web with "pluginFactory is not a constructor".
- No playback fix is universal. Packaged clients (Emby Theater, Xbox, some TV apps) may never load the server-patched web modules. Report per client what is proven and what is assumed.
- Spend API quota sparingly: handles, channel IDs and playlist IDs instead of `search.list`.
- Evidence from Fire TV or tablets only counts if the server was not restarted during the test.

## Recording decisions

- A real decision gets a `DECISIONS.md` entry with the reason and the rejected alternatives. A non-obvious bug fix (problem, cause, fix, lesson) and a failed attempt are recorded there too, the failed attempt under "Verworfen". Every entry states the reason, not just the fact.
- If `DECISIONS.md` rejects an idea, take another route or add a new entry that supersedes the old one with a new reason.

## Code map

- Before relying on architecture documentation, run `node tools/code-map.mjs check`. A failure means map or review is stale; it is not permission to ignore the map.
- Tracked files, including Markdown such as this one, are map inputs. After a change, regenerate as described in `docs/CODE_MAP_MAINTENANCE.md` and commit `docs/CODE_MAP.md`, `docs/code-map.json` and the manifest with it.
- Correct affected explanations in `docs/CODE_GUIDE.md` and the flow definitions. Run `review --confirm-reviewed` only after an actual source review, never just to turn the check green.
- Search `docs/CODE_MAP.md` and `docs/CODE_GUIDE.md` for the topic; do not read them whole.
- Keep syntax-extracted facts, reviewed architecture and observed runtime behaviour apart. A successful build does not establish support in every Emby client.
- Code-map tooling is development-only: keep tool and private-test C# excluded from the plugin build, no hooks, watchers or runtime dependency.
- No live configuration, credentials, tokens, logs or deployment identifiers in the map or documentation. Do not edit README as a side effect of map maintenance.

## Commits

- No AI attribution in commits or pull requests: no `Co-Authored-By` trailer, no "Generated with" line. `.claude/settings.json` turns Claude Code's trailer off.
- Commit as `eliasbruno124-dev` with `230422461+eliasbruno124-dev@users.noreply.github.com`, never as `root` or a machine user. Check `git config user.name` and `user.email` before the first commit in a clone.
