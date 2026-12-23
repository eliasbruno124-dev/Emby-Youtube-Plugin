# Google sign-in

Optional and off by default. When an administrator enables it, each Emby user
can connect their own YouTube account under **My YouTube** and gets a private
folder **My YouTube account** with:

- **Subscriptions**: one folder per subscribed channel with its uploads,
  newest first. Shorts are included when Shorts are enabled; unlike a normal
  channel there are no separate Videos, Shorts and Live subfolders.
- **Playlists**: the user's own playlists, including private and unlisted ones.
- **Liked videos**.

Watch Later and watch history are **not** available. YouTube's Data API has
returned empty lists for them since 2016. To show Watch Later anyway, copy it
into a normal playlist and add that playlist to the plugin's Watch Later setting.

Channels subscribed to in a third-party YouTube app can be missing under
**Subscriptions**. They show up on youtube.com, but YouTube's Data API does not
always report them. Unsubscribing and subscribing again on youtube.com or in the
official app brings them in.

Access is read-only (`youtube.readonly`). The plugin cannot like, subscribe,
or change anything in the account.

## How sign-in works

The server has no public address, so the plugin uses Google's sign-in for
TV and other limited-input devices:

1. The user selects **Sign in with Google** under **My YouTube**.
2. The page shows a short code and the address `google.com/device`.
3. On any phone or computer, the user opens that address, enters the code and
   approves.
4. The server keeps checking with Google in the background; the page updates
   itself when the sign-in completes.

No redirect URL, port forwarding or public hostname is needed.

## Administrator setup

Use the same Google Cloud project as your YouTube Data API key.

The setup guide in the plugin settings shows each step with a screenshot and a
direct link. Short version:

1. **Google Auth Platform → Branding** (choose *External* if Google asks):
   app name, your e-mail, **Application home page** and **Application privacy
   policy link**, and their domain under **Authorized domains**. Without the two
   links Google keeps *Publish app* greyed out. The plugin's own pages work:
   `https://github.com/eliasbruno124-dev/Emby-Youtube-Plugin`, this file as
   privacy policy, and `github.com` as authorized domain.
2. **Data Access**: add the scope
   `https://www.googleapis.com/auth/youtube.readonly`.
3. **Audience → Publish app**, so the status is **In production**. While it is
   in *Testing*, Google ends every sign-in after 7 days. Google does not need to
   verify a household app (up to 100 users); the yellow "requires verification"
   banner can be ignored, and users only see a "Google hasn't verified this
   app" notice once and continue via *Advanced*. None of this costs anything.
4. **Clients → Create client**, application type **TVs and Limited Input
   devices**. Copy the client secret before closing the dialog; if it is lost,
   use *Add secret* on the client page.
5. In the plugin settings, under **Google Sign-In**, enable the option and
   enter the client ID and client secret. Save.

Changing the client ID later invalidates all existing sign-ins; users must
sign in again.

## Privacy and storage

- The account folder is visible only to the Emby user who signed in, also when
  personal channels are set to **All users**. Videos in it carry no studio
  name, so the channel names do not show up in library-wide search.
- The long-lived Google token is stored per user in the same encrypted profile
  store as personal API keys (Emby data directory, `youtube-personal`).
  Short-lived access tokens are kept in memory only. No token is returned by
  any API, written to a log or put into a URL.
- Account responses are cached in memory for this user only and never written
  to the plugin's disk cache.
- **Sign out** deletes the token and revokes it at Google. If revocation fails,
  remove the app under your Google account's *Third-party apps & services*.
- Turning the admin option off keeps saved sign-ins but stops using them.
  Users can still sign out.

Google also ends a sign-in when the user revokes the app, when it is unused for
six months, or when the user has more than 100 sign-ins for the same client.
The page then shows that the user must sign in again.

## Quota

All account requests count against the project that owns the OAuth client.
Emby fills these folders during its channel refresh (after a restart, a
settings change, a sign-in, and Emby's scheduled **Refresh Internet Channels**
task), not when a folder is opened. Each refresh reads the whole account
folder; every list call costs 1 unit per page of 50 entries:

| Part | Request | Cost per refresh |
| --- | --- | --- |
| Sign-in (account name, once) | `channels.list mine=true` | 1 |
| Subscriptions | `subscriptions.list mine=true` | 1 per 50 channels (max. 20) |
| Each subscribed channel | `playlistItems.list` (uploads) + `videos.list` | 2 per 50 videos, up to **Max channel videos** |
| Playlists | `playlists.list mine=true`, then as above per playlist | 1 per 50 playlists + 2 per 50 videos |
| Liked videos | `channels.list mine=true`, then as above | 1 + 2 per 50 videos |

Example: 150 subscriptions with **Max channel videos** at 50 cost about 300
units per refresh, out of a default daily quota of 10,000. A higher video limit
multiplies the channel part. Lists are cached for 30 minutes.

## Clients

The folder uses Emby's normal channel folders, so it appears in native clients
too. Sign-in itself needs the **My YouTube** web settings page (Emby Web or a
browser); TV apps cannot start it.
