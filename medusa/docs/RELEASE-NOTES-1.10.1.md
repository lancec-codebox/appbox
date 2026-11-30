# Medusa 1.10.1

- **Video quality is now right for every video.** The quality you pick (720p by default) is a ceiling: Medusa takes the largest resolution not above it, counted on the short side, so a vertical 720x1280 video counts as 720p. At equal resolution it prefers H.264 video and AAC audio, and otherwise takes VP9 or AV1 rather than dropping to a lower resolution. The file is still MP4.
  Before, Medusa asked only for MP4 video filtered on height: when YouTube offered no MP4 at that height, or the video was vertical, it quietly took YouTube's 360p single file (a 2-hour "720p" download was 225 MB).
- **1080p** is a new quality choice (720p stays the default).
- **What you got is shown.** The item page shows the resolution of the downloaded file (read from the file, not from YouTube's list), and the download's message says when the file is a whole step below what you asked for, e.g. "Downloaded 360p: YouTube offered nothing closer to 720p for this video." Items downloaded before 1.10.1 still show the size YouTube listed.
- The index node's MP4 retry after a 403 uses the same request.
- Not verified on a phone yet.
