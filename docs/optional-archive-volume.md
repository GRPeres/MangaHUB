# Optional MangaDex archive volume

For a separate removable archive disk, keep the active cache bind mount unchanged and mount the archive disk at `/mangadex-cache/archive`. Create an empty `.mangahub-archive-volume` file in the archive disk's host directory (not in the SSD copy). Set `MangaHub__MangaDexArchiveRequireMarker: 'true'` in the API container.

Without the marker, normal reading uses the active cache or fetches a missing chapter from MangaDex. It does not search or populate the SSD's archive directory. Archive cleanup and integrity jobs fail and use the usual maintenance failure issue workflow. Titles unavailable from MangaDex cannot be recovered until their archive is accessible again.

Stop the app before unmounting or replacing the disk. If TrueNAS cannot start the container because the bind source is absent, temporarily remove only the archive bind mount, leaving the marker requirement enabled and the active cache mount unchanged. Restore the archive mount and recreate the container after the disk returns. The marker cannot protect against a stalled kernel filesystem operation or make an invalid container mount start.
