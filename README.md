# Broadcast Atlas Ratings for Jellyfin

A free Jellyfin plugin that counts your Live TV viewing, anonymously, in
[Broadcast Atlas](https://broadcastatlas.com)'s open TV ratings, shown there as
"reported by partner apps".

**Set up channels, the TV guide and this plugin step by step:
<https://broadcastatlas.com/jellyfin>**

## Install

1. Dashboard > Plugins > Repositories: add a repository named `Broadcast Atlas`
   with the URL `https://broadcastatlas.com/jellyfin/manifest.json`.
2. Catalog: install **Broadcast Atlas Ratings**, then restart Jellyfin.
3. Settings: Dashboard > Plugins > Broadcast Atlas Ratings.

## What it counts and sends

- Whole minutes of real Live TV playback per channel on your server. Paused or
  stopped doesn't count; movies, shows, music and recordings are never looked at.
- Only channels whose playlist entry carries an iptv-org channel ID (`tvg-id`,
  such as `DWNews.de@SD`), as Broadcast Atlas's and iptv-org's playlists do.
  Other channels are skipped and only counted on your server as "unmatched".
- Once an hour, for the finished hour, it sends `POST https://broadcastatlas.com/api/v1/report`:

  ```json
  {"key":"bar_…","app":{"name":"jellyfin-plugin-broadcastatlas","version":"1.0.0.0"},
   "period":{"start":"2026-12-16T10:00:00.000Z","end":"2026-12-16T11:00:00.000Z"},
   "entries":[{"channel":"DWNews.de@SD","minutes":15}]}
  ```

  The key is a random one Broadcast Atlas gives the plugin with its first
  reply, kept in the plugin's settings. Nothing else is sent: no user names,
  device IDs, library contents or stream addresses.
- Each hour is sent once and never retried in a loop. A refused key (401) is
  forgotten, a blocked one (403) stops reporting, and "wait" answers (429/503)
  are respected for as long as `Retry-After` says.

## Settings

- **On/off**: installing is the opt-in; off stops counting at once and drops
  minutes not yet sent.
- **Test mode**: uses a Broadcast Atlas test key; reports are checked and
  stored as tests, never counted.
- The last report's time and result, and how many unmatched plays were skipped.

For a quick end-to-end check, the environment variable
`BATLAS_TEST_INTERVAL_MINUTES` (1-60) shortens the report interval, in test mode only.

## Build and test

```sh
dotnet test Jellyfin.Plugin.BroadcastAtlas.sln
```

The Jellyfin version it builds for is set once, in `Directory.Build.props`
and the workflow's `JELLYFIN_VERSION`. Tagging `v1.0.0.0` makes GitHub
Actions publish the release zip and its manifest entry.

## License

GPL-3.0-only, like Jellyfin's own plugins.
