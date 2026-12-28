# Bridge provider

Bridge lets Subsonic clients search and play music from a self-hosted catalog. You can
write the adapter in any language. It serves search results, metadata and audio over HTTP,
and Octo-Fiesta handles the Subsonic requests and saves tracks to the library.

## Use a bridge

Run a trusted bridge, then set the following values in your Compose environment. Use HTTPS when sending a token outside a trusted private network.

```sh
MUSIC_SERVICE=Bridge
BRIDGE_URL=http://my-bridge:8090
# Optional bearer token
BRIDGE_TOKEN=
```

Without octo-fiesta's Compose file, the same settings are `Subsonic__MusicService=Bridge`,
`Bridge__Url` and `Bridge__Token`. `Bridge__DownloadPath` saves this provider's songs in a folder of
their own, as for every provider.

At startup octo-fiesta checks the bridge. A successful check looks like this.

```
Bridge
  URL: http://my-bridge:8090/
  Bridge: REACHABLE
    -> my-bridge, API version 1, audio as audio/mp4
```

`NOT CONFIGURED` means `BRIDGE_URL` is missing, `REFUSED` that the bridge rejected the token, and an
HTTP status that something else answers at that address. Once it is reachable, a search in your music
app lists the bridge's songs, and playing one downloads it into your library.

## Write a bridge

A bridge returns JSON for metadata requests. Give each item a stable ID that can be used as a URL
path segment. Octo-fiesta stores these IDs in its library mappings. Durations are whole seconds.
Cover URLs must be accessible to octo-fiesta without a bearer token.

When `BRIDGE_TOKEN` is set, every request carries `Authorization: Bearer <token>`. Answer 401 to a
wrong one.

An unknown id, and an optional endpoint the bridge does not serve, answer 404, which octo-fiesta
takes as nothing found. Any other error status is logged and also shows as nothing found.

### Endpoints

| Request | Answer |
|---|---|
| `GET /` | `{ "name": "my-bridge", "version": "1", "audio": { "contentType": "audio/mp4", "bitRate": 128 } }`. `audio` is optional. |
| `GET /search?q=&songs=&songOffset=&albums=&albumOffset=&artists=&artistOffset=&playlists=&playlistOffset=` | `{ "songs": [Song], "albums": [Album], "artists": [Artist], "playlists": [Playlist] }` |
| `GET /songs/{id}` | Song |
| `GET /albums/{id}` | Album with its `songs` |
| `GET /artists/{id}` | Artist with its `albums` |
| `GET /playlists/{id}` | Playlist with its `songs` |
| `GET /songs/{id}/audio` | The song's audio file |
| `GET /songs/{id}/radio?count=` | `[Song]`: songs to play after it. Optional. |
| `GET /artists/{id}/similar?count=` | `[Artist]`: artists like it. Optional. |

`/` is the startup check. Its `audio` names the format `/songs/{id}/audio` serves (`audio/mp4` for
AAC, `audio/mpeg` for MP3, `audio/flac`) and its bit rate in kbps; clients are shown that format before
a song is downloaded. Without it they are told MP3.

Each count limits the number of items to return for that kind. Skip kinds with a count of zero.
Octo-fiesta sends zero offsets because its provider interface accepts limits only.

The audio answer is the whole file, playable as it is (an MP4 that states its duration in its header,
for example). Its `Content-Type` names the format, as `/` does. Send `Content-Length` when known
to support playback while downloading when that setting is enabled.

### Objects

Omit optional fields marked `?` or send `null` when unknown.

```jsonc
// Song
{ "id": "s1", "title": "One More Time", "artists": [{ "id": "a1", "name": "Daft Punk" }],
  "album": { "id": "al1", "title": "Discovery" }, // ?
  "track": 1, "disc": 1, "duration": 320, "year": 2001, // ?
  "cover": "https://bridge.example/covers/al1.jpg", // ?
  "isrc": "GBDUW0000053", "explicit": false } // ?

// Album
{ "id": "al1", "title": "Discovery", "artists": [{ "id": "a1", "name": "Daft Punk" }],
  "year": 2001, "cover": "https://…", "songCount": 14, // ?
  "type": "album", // ? album, single, ep or compilation
  "songs": [Song] } // ? only in /albums/{id}

// Artist
{ "id": "a1", "name": "Daft Punk", "picture": "https://…", // ?
  "albums": [Album] } // ? only in /artists/{id}; an album without artists is credited to this artist

// Playlist
{ "id": "p1", "title": "Workout", "owner": "Someone", "cover": "https://…", "songCount": 50, // ?
  "songs": [Song] } // ? only in /playlists/{id}
```

### How octo-fiesta uses the metadata

- A song's first artist is its artist; all of them are credited. Its album's artists are the album
  artist when the song comes with `/albums/{id}`.
- `explicit: true` hides the song when `EXPLICIT_FILTER=CleanOnly`.
- `isrc` lets `MUSICBRAINZ_LOOKUP` find the recording, and is written into the file.
- `cover` is shown while browsing and embedded in the downloaded file; a song without one uses its
  album's when it comes with `/albums/{id}`.
- With external playlists enabled, playlists appear as albums in search results.

### Try it

For a local bridge without authentication, try these metadata requests.

```sh
curl -s http://localhost:8090/ | jq
curl -s 'http://localhost:8090/search?q=daft+punk&songs=2&albums=1&artists=1&playlists=0' | jq
```
