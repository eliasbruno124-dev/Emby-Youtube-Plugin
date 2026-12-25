# Emby YouTube Plugin

Follow YouTube channels and playlists directly in Emby. The plugin brings saved channels, videos, Shorts and optional personal lists into your Emby library, using the YouTube Data API v3 for browsing and video information.

[Latest release](https://github.com/eliasbruno124-dev/Emby-Youtube-Plugin/releases/latest) · [User guide](docs/USER_GUIDE.md) · [Report an issue](https://github.com/eliasbruno124-dev/Emby-Youtube-Plugin/issues)

## Features

- Save channels by handle or ID, playlists and search folders.
- Browse trending videos, categories and optional Shorts and music folders.
- Refresh followed channels and public playlists when RSS reports a new upload.
- Enable personal channel lists and API keys per Emby user, if needed.
- Playback in Emby where supported, with optional browser embed and trailers. See the [client limitations](docs/USER_GUIDE.md#compatibility-and-playback-notes).

## Screenshots

**Saved content:** follow channels, playlists or search topics, and configure automatic playlist refreshes.

<p align="center">
  <img src="docs/screenshots/saved-content-v2.1.2.2.png" alt="Saved Content showing example search topics and playlist refresh options" width="900">
</p>

**My YouTube:** give each Emby user a private channel list and optional personal API key.

<p align="center">
  <img src="docs/screenshots/personal-options-v2.1.2.2.png" alt="The My YouTube user page showing private channel and API key controls" width="900">
</p>

Both images show the prior 2.1.2.2 plugin in an isolated Emby 4.11.0.20 test installation. The search topics are illustrative local entries; no live YouTube results or accounts were used.

[See folder options, quota settings and earlier library screenshots](docs/USER_GUIDE.md#screenshots).

## Installation

1. Download [Emby.YouTubePlugin.dll](https://github.com/eliasbruno124-dev/Emby-Youtube-Plugin/releases/latest/download/Emby.YouTubePlugin.dll).
2. Copy the file to Emby's `programdata/plugins` folder and restart Emby.
3. Open the YouTube plugin settings. Use **Setup Guide** to create and restrict a YouTube Data API v3 key, then enter it under **Settings**.
4. Add a channel, playlist or search under **Saved Content**. Changes save automatically; leave a text field or press Enter, and wait for the settings status.

Upgrading? Check the [compatibility notes](docs/USER_GUIDE.md#compatibility-and-playback-notes) first and use **Install update** in the plugin settings when available. Restart Emby only during a maintenance window, after checking active playback across the whole server.

## Configuration and help

- [Saved content and personal lists](docs/USER_GUIDE.md#saved-content)
- [Quota and refresh behaviour](docs/USER_GUIDE.md#quota)
- [Playback and server compatibility](docs/USER_GUIDE.md#compatibility-and-playback-notes)
- [Architecture and code map](docs/CODE_GUIDE.md)

The published v2.1.2.2 was tested in an isolated Emby 4.11.0.20 Linux/Docker installation for plugin loading, settings and update-error handling. Playback varies by client; physical-device support is not guaranteed by this test. Building from source needs the .NET 8 SDK; the plugin targets .NET 6.

## License and reporting a problem

[MIT License](LICENSE). For a [bug report](https://github.com/eliasbruno124-dev/Emby-Youtube-Plugin/issues), include plugin and server versions, the client and steps to reproduce it. Remove API keys and tokens from logs.

## Support

I maintain this plugin in my spare time. If it is useful to you, you can support development with a donation.

<p align="center">
  <a href="https://paypal.me/eliasbruno123">
    <img src="https://img.shields.io/badge/Donate%20with-PayPal-0070BA?style=for-the-badge&logo=paypal&logoColor=white" alt="Donate with PayPal">
  </a>
</p>
