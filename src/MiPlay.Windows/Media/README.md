# Windows system media

`WindowsMediaBridge` observes the public Windows GSMTC API. Constructing it does not
request media access or start observation. `StartAsync()` starts observation only;
it never opens an audio capture device, selects a speaker, launches a player, or
sends a playback command. Dispose it before disposing `DesktopController`.

The main window and tray can each host a `NowPlayingCard` with the same
`bridge.ViewModel`. `ArtworkBytes` contains a bounded display preview for
the appearance background; the protocol keeps the prepared output bytes separately.
WebP previews use the bundled decoder and PNG so local UI does not require a Windows
WebP extension. `NowPlayingViewModel.CreatePreview()` provides static
test data without requesting real media access.

Preferences live separately in `windows-media-preferences.json` under the existing
profile directory. This file contains the enable switch and artwork settings only;
titles, artwork, progress and other media content are never saved or logged.
Windows' built-in JPEG and PNG encoders and bundled libwebp are used. Prepare
the pinned native dependency with `python scripts/prepare-desktop-webp-windows.py`
before building from source; Windows packaging runs this automatically. WebP is
offered only when the bundled codec is available. A saved WebP preference falls
back to JPEG with an explicit summary if that library is unavailable. Source images are limited to
8 MiB and 64 million pixels; transmission is bounded by the selected 48 KiB–1 MiB
limit and maximum edge. A malformed or unavailable image does not disable song
metadata. JPEG/WebP quality 100 is not lossless; PNG ignores the quality setting.

Only sessions registered by the player with Windows are available. The capture
application is matched using its OS AppUserModelId or exact executable identifier;
an unavailable or unrecognized identity produces empty metadata rather than using
an unrelated player. GSMTC identifies the source application, not a PID, so it does
not prove which of several instances of the same application owns a session.
No lyric lookup or title-based online search is performed.

The optional Apple Music high-resolution switch defaults off, including when
loading older preferences. It checks only the dedicated `artwork.sqlite` and
image directories in the known Music library and two AMPLibraryAgent caches.
The read-only Windows SQLite connection follows the live WAL; schema changes,
unavailable files, ambiguous matches and unsupported addresses fall back to the
system cover. At most 128 recent rows and 32 MiB of images are inspected per
attempt. Byte-identical current artwork takes priority over strict spatial image
comparison. Cache times and song names never establish picture identity.

A matching cache record can supply a larger local picture or an Apple CDN image
address. The verified `Music.../v4/...` asset path format is also supported.
Only HTTPS Apple image hosts are fetched, with three checked redirects, a
15-second deadline and 8 MiB response limit; downloaded content must match the
current picture and have larger dimensions. No Apple Music catalog API,
developer token, account cookie or encrypted library database is used.

Resolution lookup runs in a separate cancellable worker, with one active request
and one replacement pending. Source, recording, duration, thumbnail and binding
changes invalidate old results. System artwork is available while lookup runs;
misses retry no sooner than 30 seconds. Preference changes re-encode the current
source. An enhanced-image encoding failure restores the system cover. Disabling
the switch immediately withdraws the old enhanced preview. Downloaded pictures
stay in bounded process memory; output still honors the chosen format/size limits.

Cinema playback and synchronization reserve a separate audio input. While that
reservation is active, the ordinary media card and forwarding are cleared and
controls are revoked; ordinary player metadata cannot identify the cinema's raw
recording endpoint. Observation resumes when ordinary playback becomes available.

Controls use the capabilities advertised by the player. Every explicit control
request captures a source/session binding revision and recording token, rechecks
the actual media and timeline after the async read, then rechecks its binding
under the same lock used to create the command. Source changes and disable clear
the current card immediately. Scrubs are revoked even when two recordings share
the same title/artist/album but have different durations. Process birth identity
uses UTC instants, matching the audio catalog's UTC timestamps. Accepted requests do not synthesize playback
state: the displayed state continues to come from Windows. No control request is
sent during startup, observation, tests or shutdown.

Observation uses a single cancellable worker, event wakeups and a one-second poll.
Metadata/image refresh is cached separately from progress. Changing source or
preferences invalidates pending results; player removal and disable clear the
forwarded media. Shutdown unsubscribes manager/session events, cancels pending
WinRT work and waits for commands and the observation worker.

Validation: `tests/MiPlay.Windows.Media.Tests` uses source-isolation and stale-command
state cases plus synthetic artwork encoded and decoded by the real Windows codecs.
It does not read actual media, control a player or capture audio. Real-player
compatibility remains a separate acceptance step.

Official API references:

- [GSMTC manager](https://learn.microsoft.com/en-us/uwp/api/windows.media.control.globalsystemmediatransportcontrolssessionmanager)
- [Session and control methods](https://learn.microsoft.com/en-us/uwp/api/windows.media.control.globalsystemmediatransportcontrolssession)
- [Playback capabilities](https://learn.microsoft.com/en-us/uwp/api/windows.media.control.globalsystemmediatransportcontrolssessionplaybackcontrols)
- [Windows image encoders](https://learn.microsoft.com/en-us/uwp/api/windows.graphics.imaging.bitmapencoder)
