# Emby YouTube Plugin – user guide

[Back to the project](../README.md)

This guide contains the setup, settings and compatibility details. The 2.1.2.2 and earlier release screenshots are identified separately; the Emby interface can differ by version.

## Features

- Add YouTube channels by `@handle` or channel ID.
- Add playlists as their own Emby folders.
- Add search folders for occasional YouTube searches.
- Create Watch Later-style folders from playlist IDs.
- Show Trending and category folders for a selected region.
- Optional music folders with the moods and genres of YouTube Music.
- Split channels into Videos and Shorts when those folders have content.
- Hide Shorts globally if you prefer a long-form-only view.
- Hide empty playlists, categories, and Shorts folders.
- Optionally show the YouTube folders at the top level and, on Emby 4.10+, add a "latest videos" row on the home screen for each saved channel (replaces Emby's combined YouTube row; can be switched back).
- Followed channels and public playlists are checked for new uploads through RSS (no API quota). The plugin refreshes just the affected folders when a feed reports a new video.
- Track estimated daily YouTube API quota usage.
- **My YouTube:** each Emby user can have their own API key and channel list (optional, enabled by the admin).
- Playback in Emby's own player, with quality and client limitations described below. An optional YouTube embed player is available in the browser.
- Optional playback of movie and series trailers from library metadata.


## Screenshots

### Plugin interface from release 2.1.2.2

Actual Emby 4.11.0.20 test installation, with no API key or live provider content. The saved search topics are local examples, not retrieved results.

**Saved content and playlist refresh**

<img width="900" alt="Saved content with two illustrative search topics and playlist refresh settings" src="screenshots/saved-content-v2.1.2.2.png" />

**Folder and display options**

<img width="900" alt="Home placement, Trending, Categories, Music, Shorts and sorting controls" src="screenshots/folder-options-v2.1.2.2.png" />

**Personal channel and API key settings**

<img width="900" alt="My YouTube user preferences for private channels and key" src="screenshots/personal-options-v2.1.2.2.png" />

**API quota and setup**

<img width="900" alt="Locally tracked API quota and key setup" src="screenshots/settings-v2.1.2.2.png" />

### Earlier release screenshots

The images below are retained from the original project documentation to illustrate the previous setup workflow and library views. They are not a current release or playback test.

### Setup Guide

<img width="740" alt="Setup guide 1" src="screenshots/setup%201.png" />
<br>
<img width="740" alt="Setup guide 2" src="screenshots/setup%202.png" />
<br>
<img width="740" alt="Setup guide 3" src="screenshots/setup%203.png" />
<br>
<img width="740" alt="Setup guide 4" src="screenshots/setup%204.png" />
<br>
<img width="740" alt="Setup guide 5" src="screenshots/setup%205.png" />

### Emby Root Folder

<img width="900" alt="Emby root folder" src="screenshots/Root%20Folder.png" />

### Channel Folders

<img width="900" alt="Channel folder layout" src="screenshots/channel%20folder.png" />

### Video Listing

<img width="900" alt="Trending video listing" src="screenshots/trending%20videos.png" />

## Requirements

- Emby Server (see the tested versions below).
- A YouTube Data API v3 key from Google Cloud. The built-in Setup Guide walks you through creating one.
- .NET 8 SDK or newer, only for building from source. The plugin targets .NET 6.

For public content, restrict the API key to the YouTube Data API in Google Cloud. Optional Google sign-in requires separate OAuth setup.

## Installation

1. Download [`Emby.YouTubePlugin.dll`](https://github.com/eliasbruno124-dev/Emby-Youtube-Plugin/releases/latest/download/Emby.YouTubePlugin.dll)
   from the [latest release](https://github.com/eliasbruno124-dev/Emby-Youtube-Plugin/releases/latest).
2. Copy the DLL into Emby's `programdata/plugins` folder.
3. Restart Emby.
4. Open the YouTube plugin settings.
5. Use the **Setup Guide** tab to create a YouTube Data API v3 key.
6. Paste the API key into the **Settings** tab.
7. Add a channel, playlist or search entry under **Saved Content**. Changes save automatically; leave a text field or press Enter, and wait for the settings status.

If you are updating from an older version, check the compatibility notes before updating Emby. The plugin also has an update notice in its settings; an installed update takes effect after a server restart. Check active playback across the whole server before restarting.

Useful Google Cloud pages:

- YouTube Data API v3: https://console.cloud.google.com/apis/library/youtube.googleapis.com
- Credentials: https://console.cloud.google.com/apis/credentials

## Saved Content

The **Saved Content** field accepts:

- `@handle`, for example `@MrBeast`
- Channel IDs starting with `UC...`
- Playlist IDs starting with `PL...`
- Links to a channel or playlist on youtube.com; the settings page turns them into a handle or ID
- Plain search text

Handles, channel IDs, and playlist IDs are the best options because they avoid the separate daily `search.list` limit. Plain search text works too, but each result page uses one Search Queries call.

The **Watch Later Playlists** field accepts playlist IDs. Each playlist becomes its own top-level folder and can be checked regularly for new videos.


## My YouTube

Administrators can enable **Allow personal API keys** and **Allow personal channels**
independently in the plugin settings. Both are off by default. In Emby Web,
open your avatar menu, choose **App settings**, then **My YouTube** under your
personal settings to save your own key or follow channels by `@handle` or `UC...`
channel ID.
Personal settings are managed in Emby Web. Supported native clients can browse the resulting folders.

The administrator chooses **Only the owner** to show each user's channels directly
in their YouTube root beside the common channels, without a **My YouTube**
subfolder. Other users cannot browse these personal entries. **All users** also
adds them to the common YouTube catalog.
With **All users**, there is no extra **My YouTube** folder, because the channels
are already in the common list – unless a user has their own API key. The
**My YouTube** settings page is always available.
Personal channels use the user's enabled key when present, otherwise the server
key; common channels use the server key. A failing personal key does not silently
fall back to the server key.

These are plugin-managed subscriptions. Separately, an administrator can allow
an optional, read-only **Google sign-in** that shows a user's own subscriptions,
playlists and liked videos in a private folder; see [Google sign-in](GOOGLE_SIGNIN.md).
Channels you subscribed to in a third-party YouTube app can be missing there, because
YouTube's Data API does not always report those subscriptions. Unsubscribing and
subscribing again on youtube.com or in the official app brings them in.
See [personal settings](PERSONAL_YOUTUBE.md) for details and client limitations.

## Quota

Most browsing uses low-cost YouTube API endpoints:

| Action | Endpoint | Typical cost |
| --- | --- | --- |
| Channel uploads | `playlistItems.list` | 1 unit |
| Playlist videos | `playlistItems.list` | 1 unit |
| Video details | `videos.list` | 1 unit per batch |
| Categories | `videoCategories.list` | 1 unit |
| Music playlists (optional) | `playlistItems.list`, when a playlist is opened | 1 unit |
| Search folders | `search.list` | 1 Search Queries call |

The plugin caches responses on disk. Search results are cached longer because
`search.list` has a separate default limit of 100 calls per day, while most
other endpoints share the regular 10,000-unit daily bucket. Cached channel upload
lists expire after 55 minutes and refresh on the next request. The quota panel
estimates requests using the shared server key; personal-key requests are kept
separate.

New uploads are found through YouTube's public RSS feeds, which use no API quota.
The plugin aims to check each channel and public playlist once a minute.
Larger libraries take longer. When a feed lists a
new video, only that channel's or playlist's folder is reloaded, which costs about
1 to 2 units. A playlist feed shows its first 15 entries only, so videos added at
the end of a long playlist still appear with the next channel scan. YouTube's
feeds sometimes fail. When the feed server answers with errors, the plugin pauses the
check for 5 to 30 minutes. The video then appears with the next successful check or
the regular channel scan.

## Compatibility and playback notes

- Videos play in Emby's own player by default, up to 1080p. **Maximum quality** in the settings raises the limit to 4K; above 1080p this needs Emby 4.11 or newer and a server that decodes on the GPU. When Emby transcodes, the output is capped at 30 fps. Running livestreams do not play in the Emby player. To use the YouTube embed player in the browser instead, turn off **Use the Emby player** and reload the app. If Emby playback fails, the plugin does not switch to the embed player by itself.
- **Play movie and series trailers in the Emby player** (off by default, independent of **Use the Emby player**): the YouTube trailer links in your movie and series metadata become local trailers. The first time a trailer is opened, the plugin adds up to five trailer entries to that title; they hold no files and use no API quota. A trailer file of your own takes precedence. Turning the option off removes these entries again. Trailers play without subtitles; cinema mode intros are not affected. The Emby Trailers channel plugin is not needed.
- Video information comes from the official YouTube Data API v3.
- Audio tracks, subtitles and chapters are available when the video has them; how you pick them depends on the Emby app. Videos with several audio languages start with the original one.
- If YouTube does not answer or the quota is used up, the folders keep their videos and watched marks until the next successful refresh.
- Resume and player cleanup depend on the Emby client. Bundled players may not use the server-side fixes.
- Google sign-in is optional, read-only and off by default ([details](GOOGLE_SIGNIN.md)). Watch Later and watch history are not available through YouTube's API. Personal API keys and channel lists are set under **My YouTube**.
- Version 2.1.2.1 was tested with Emby Server 4.10.3, 4.11.0.20, 4.11.0.27 and 4.11.0.28 (beta) on Linux/Docker. Earlier versions also ran on 4.9.1 and 4.10.2.
- Emby 4.11.0.26 and newer need plugin version 2.1.2.0 or newer. Older plugin versions lose their channel folders there, and personal folders are deleted. Update the plugin first, then Emby.
- Emby 4.11.0.24 and newer check every device against your Emby plan when playback starts. If Emby refuses a device (`PlanLimitExceeded`), the plugin passes Emby's message on; this affects all media, not only YouTube.
- The plugin measures the server's connection to YouTube when a video starts or after seeking, starts in the best quality that fits and changes it during playback when the connection gets slower or faster. With Intel Quick Sync, and for VP9 on NVIDIA, the quality stays at the value from the start. Every start writes a line with the measured speed and the chosen quality to the Emby log.
- After updating, restart Emby. If the web app still looks outdated, clear its browser cache.

## License

This project is licensed under the MIT License. See [LICENSE](../LICENSE) for details.

## Reporting a problem

Open a [GitHub issue](https://github.com/eliasbruno124-dev/Emby-Youtube-Plugin/issues) with your plugin version, Emby Server version, platform, client and steps to reproduce the problem. Include a relevant log excerpt if possible, with API keys, tokens and personal details removed.

## Support

I maintain this plugin in my spare time. If it is useful to you, you can support development with a donation.

<p align="center">
  <a href="https://paypal.me/eliasbruno123">
    <img src="https://img.shields.io/badge/Donate%20with-PayPal-0070BA?style=for-the-badge&logo=paypal&logoColor=white" alt="Donate with PayPal">
  </a>
</p>
