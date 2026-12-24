# Windows system media

`WindowsMediaBridge` observes the public Windows GSMTC API. Constructing it does not
request media access or start observation. `StartAsync()` starts observation and
subscribes to explicit playback keys from connected MiPlay receivers. Startup
never opens a capture device, selects a speaker, launches a player or sends a
playback command. Dispose the bridge before disposing `DesktopController`.

The main window and tray can each host a `NowPlayingCard` with the same
`bridge.ViewModel`. `ArtworkBytes` contains a bounded display preview for
the appearance background; the protocol keeps the prepared output bytes separately.
WebP previews use the bundled decoder and PNG so local UI does not require a Windows
WebP extension. `NowPlayingViewModel.CreatePreview()` provides static
test data without requesting real media access.

Preferences live separately in `windows-media-preferences.json` under the existing
profile directory. This file contains enable switches, artwork settings and the QQ
lyrics preferences; the production observer never saves or logs titles, artwork,
progress or lyric bodies. Explicit QQ associations live in
`windows-qq-lyrics-bindings.json` as hashed recording fingerprints plus QQ IDs,
without titles or lyric bodies.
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
The optional QQ lyrics reader uses QQ's own cache, confirmed recording mappings,
an opt-in read-only current-song ID adapter, and QQ-only candidate search. A search
match is always labeled separately from a verified current native ID.

QQ lyrics are experimental and default off, including after loading an older
configuration. Once enabled, local lookup is automatic: a matching confirmed ID
is tried first, followed by an enabled current-ID adapter, strict local matching,
QQ candidate search, and optional fuzzy local fallback. There is no separate switch to
disable the strict lookup. It accepts only a native `QQMusic.exe` session with
complete title, artist, album and duration, a matching filename, matching decoded
metadata, a bounded timeline, and no conflicting candidate. The cache directory
comes from QQ's own `WebkitCachePath.ini`; it is read-only and is not discovered by
recursively scanning disks. A local match does not prove that Windows exposed
QQ's current song ID.

`AllowFuzzyMatch` is a separate, default-off local fallback after strict matching
fails. Upgrades never derive it from the previous strict-local setting. Both the
filename and decoded title/artist/album must still match, including version labels;
only duration proximity and cross-candidate content agreement are relaxed. Valid
candidates are chosen deterministically by nearest duration, then QRC preference,
then stable filename order. The status explicitly says fuzzy matching. Original
timestamps are retained without stretching to the player's duration, and format,
file-size and protocol limits remain in force.

The user can instead confirm the current recording with a QQ share link, numeric
song ID or songmid. Only bounded HTTPS QQ redirects and exact-ID QQ requests are
allowed, without account cookies or credentials. Returned IDs and recording metadata
are checked, and the live binding is rechecked before saving. This web interface is
not a stable public SDK. A late reply or a different recording cannot overwrite the
current song's lyrics.

The read-only native identity adapter defaults off. It requires one same-user
QQ process, a unique disk PE code pattern and explicit initializer layout, matching
relocated runtime code, bounded stable song fields, matching SMTC metadata, and QQ
exact-ID metadata verification. The process is rechecked after network waits. It
does not scan arbitrary remote memory, write memory, inject code, or read QQ account
structures. Unknown layouts fail closed. The known QQ 22.71 build passed one stable
live read/API cross-check; this does not certify all QQ builds or track transitions.

QQ-only online search defaults on within the lyric feature and is independently
switchable. At most eight candidates are scored without stripping version labels;
only one unambiguous strong title/artist/album/duration match can auto-fetch lyrics.
Otherwise the user chooses a displayed version. One-time selection stays in memory;
remembered corrections save only a recording fingerprint, IDs and an explicit-selection
flag. They may intentionally override current tags and are labeled as user choices,
never native identity proof. Search refresh retains the playing lyric body and stale
UI selections are revoked when the recording or source changes.

QQ PC QRC masking and custom DES/zlib are decoded in C#, with bounded input and
decompressed output. Original line/word times are retained internally; the current
transport sends complete line-synchronized LRC within the 16 KiB UTF-8 protocol
limit. The QQ offset is applied once, and embedded quotes do not truncate the
lyric payload. Translation/romanization is not automatically merged into the sent
text. Native helper attribution, fixed revisions and Apache-2.0/MIT licenses are in
`Lyrics/ThirdParty/NOTICE.txt` and its sibling license files and ship with Windows.

Lyric reading uses one cancellable background task and one pending replacement.
Missing results retry about every three seconds; successful results are rechecked
about every thirty seconds. Cache indexes are reused and lyric decoding never runs
on the audio capture/encoding thread. Track/source/binding changes or disabling
revoke old text. A temporary same-recording I/O/network failure may retain the
current lyrics; results that fail the active matching rules or format validation
clear them. Strict conflicts never become a strict result, but an explicitly
enabled fuzzy fallback may select a candidate under its documented rules and must
retain its fuzzy label. Lyric bodies remain in the sender's current memory and
are not written to app preferences, diagnostics or automatic logs. QQ's existing
cache files are not changed.

See [Windows QQ lyrics](../../../docs/windows-qq-lyrics.md) for source restrictions,
usage and the explicit live-probe boundaries. The initial strict current-player
probe on 2026-12-03 was rejected, while the user's exact shared recording returned
66 lines / 2771 UTF-8 bytes and passed the existing lyric protocol round trip.
That source-only result was not the active playback snapshot, did not exercise the
later fuzzy option, and does not prove speaker display or scrolling synchronization.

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

Normal standard and cinema playback share the selected Windows player's media
information, including verified QQ lyrics. Audition and synchronization tests
explicitly set `SuppressOrdinaryMedia`; only that reservation clears media and
revokes playback controls. A raw recording/virtual endpoint does not itself identify
which player supplied its audio, so media still follows the existing Windows
session selection and capture-application isolation rules.

Controls use the capabilities advertised by the player. Every explicit control
request captures a source/session binding revision and recording token, rechecks
the actual media and timeline after the async read, then rechecks its binding
under the same lock used to create the command. Source changes and disable clear
the current card immediately. Scrubs are revoked even when two recordings share
the same title/artist/album but have different durations. Process birth identity
uses UTC instants, matching the audio catalog's UTC timestamps. Accepted requests do not synthesize playback
state: the displayed state continues to come from Windows. No control request is
sent during startup, observation, tests or shutdown.

The receiver path accepts only complete NOTIFY payloads for `key-pause`,
`key-resume`, `key-prev`, `key-next` and `key-seek` (big-endian milliseconds).
Playback state reports and key releases never operate the player. The control
reader queues the current binding and connection token without waiting for WinRT.
The worker rechecks the selected session, track and capabilities. Explicit pause
and resume never toggle. The `receiver-media` log records the action and outcome
without media details. No global keyboard events are sent.

Observation uses a single cancellable worker, event wakeups and a one-second poll.
Metadata/image refresh is cached separately from progress. Changing source or
preferences invalidates pending results; player removal and disable clear the
forwarded media. Shutdown unsubscribes manager/session events, cancels pending
WinRT work and waits for commands and the observation worker.

Validation: `tests/MiPlay.Windows.Media.Tests` uses source-isolation and stale-command
state cases plus synthetic artwork encoded and decoded by the real Windows codecs.
`tests/MiPlay.Windows.Lyrics.Tests` covers synthetic lyric formats, matching,
asynchronous state and mocked exact-ID HTTP. These suites do not read actual media,
control a player or capture audio. Explicit developer probes are separate from the
unit/native-UI suites; real-player association and receiver lyric display remain
separate acceptance steps.

Official API references:

- [GSMTC manager](https://learn.microsoft.com/en-us/uwp/api/windows.media.control.globalsystemmediatransportcontrolssessionmanager)
- [Session and control methods](https://learn.microsoft.com/en-us/uwp/api/windows.media.control.globalsystemmediatransportcontrolssession)
- [Playback capabilities](https://learn.microsoft.com/en-us/uwp/api/windows.media.control.globalsystemmediatransportcontrolssessionplaybackcontrols)
- [Windows image encoders](https://learn.microsoft.com/en-us/uwp/api/windows.graphics.imaging.bitmapencoder)
