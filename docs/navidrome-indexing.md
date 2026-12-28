# Navidrome indexing

These options work independently and default to off. Use them when Octo-Fiesta writes to a directory mounted as the root of one Navidrome library. For example, the same directory can be mounted at `/app/downloads` in Octo-Fiesta and `/music` in Navidrome. Set `NAVIDROME_LIBRARY_ID` to that library's numeric ID (default `1`).

## Scan downloaded folders

Set `NAVIDROME_TARGETED_SCAN=true` to request a quick scan of each saved file's parent folder and its descendants. This uses the existing Subsonic admin credentials. No API v1 token is needed. `DISABLE_LIBRARY_SCAN=true` still takes precedence.

Octo-Fiesta batches saves for 250 ms and waits for an active scan before starting the next batch. A normal library-wide quick scan covers the batch if a target is rejected, the request is too long, or any folder cannot be targeted safely. This includes files directly in the root, provider overrides outside the shared root, and folders containing `_` or `%`. Navidrome 0.66.0 can interpret these characters as wildcards during selective scans. Older servers may ignore the target parameter.

## Resolve a saved track by path

Enable `ND_DEVAPIV1=true` in Navidrome and obtain a bearer grant with the `read` scope and access to the selected library. API v1 is experimental. Use HTTPS or a trusted private network and keep the grant secret.

Set `NAVIDROME_EXACT_TRACK_LOOKUP=true` and supply the grant as `NAVIDROME_API_TOKEN` in Octo-Fiesta. When a client needs a saved song's ID, Octo-Fiesta requests the track by library ID and relative file path. An empty or ambiguous result does not trigger a guess by title. Without a grant, when the API is unavailable, or for files outside the shared root, the normal Subsonic lookup applies.

For a favorite to be forwarded after downloading a remote track, use the existing `STAR_MODE=DownloadAndFavorite` setting.

Without Compose, use `Subsonic__NavidromeTargetedScan`, `Subsonic__NavidromeExactTrackLookup`, `Subsonic__NavidromeLibraryId` and `Subsonic__NavidromeApiToken`.
