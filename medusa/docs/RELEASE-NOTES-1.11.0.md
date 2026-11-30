# Medusa 1.11.0

- Library storage: every finished library download (and, on request, existing items) is uploaded with all its stored subtitle files to Cloudflare R2 (7-day cache, `cache/<mediaId>/<file>`) and to Nexis (the lasting copy, `medusa/library/<mediaId>/<file>`). Nexis pulls from R2 with Put Block From URL in 100 MiB blocks; without R2 keys, or if Azure refuses the pull, Medusa uploads directly in 8 MiB blocks. One item at a time, WiFi by default, resumable.
- Settings > Library storage: R2 endpoint, access key id, secret (encrypted, redacted in logs), Upload my library, mobile data switch, Test. Setup file/QR accept r2Endpoint, r2AccessKeyId, r2SecretAccessKey.
- Item page: upload status with Retry, and Clear local copy once the video is in Nexis. Playing a cleared item is not supported in this version.
- Play position: saved on pause, every 15 s and on exit in state.json (with sync anchors); resumes except within 10 s of the start or 30 s of the end; Start over in the player menu; `GET /v1/media/{id}` reports `position`. state.json is copied to Nexis at most every 2 minutes while playing and on pause/exit.
- No hash check: a file counts as stored when the final commit succeeds. Medusa never deletes from R2 (a 7-day lifecycle rule does).
