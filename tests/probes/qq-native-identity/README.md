# QQ native current-song identity probe

Developer-only, explicitly invoked read-only verification for native Windows QQ.
The product setting is optional and is controlled by the media integration.

Build `QqNativeIdentityProbe.csproj` with the repository .NET 10 SDK and run the
resulting DLL with `--current`. It needs access to the interactive user's QQ SMTC
session and read access to that same user's QQMusic process. It does not elevate
itself, adjust privileges, control playback, install anything, or inject code.

The probe checks, in order:

1. Exactly one QQ SMTC session and one identifiable same-user QQMusic.exe.
2. The loaded QQMusic.dll belongs to the executable's directory and is PE32.
3. A single public opcode signature occurs in bounded disk executable sections;
   its operands reference a writable data structure with the known x86 layout.
4. The actual runtime instruction bytes equal the disk bytes after known PE
   address relocation. Only this fixed instruction range is read from the module.
5. Two bounded current-song snapshots agree on numeric songid, title, artist,
   album and duration, and three metadata fields match the SMTC input. Each UTF-8
   text field is limited to 1024 bytes and is read only through its fixed descriptor.
6. QQ's exact-ID API returns the same ID and independently matching complete
   metadata/positive duration, a second native read retains the ID/process birth,
   and the SMTC track fingerprint is unchanged.

Progress and playback-state scalars do not determine song identity: seeking or
pausing the same recording must not invalidate its ID. On the measured QQ22.71,
ending playback preserves ID and metadata while reporting duration=0, progress=0,
state=2. A zero native duration remains UNKNOWN in the returned identity; it is
never filled from the older SMTC snapshot. The production resolver must perform
the exact-ID API duration check before using it to fetch or send lyrics.

Output contains only IDs, version, counts, hashes, numeric playback scalars,
static statuses and verification booleans. No metadata text, lyric body, raw
memory, audio, account identifiers or credentials is written. `LayoutImageBytesRead`
counts this reader's explicit full PE image reads, not Windows' version-resource
or module-enumeration internals. A warm layout lookup reads no full PE image.
Unsupported layouts are cached negatively until PID/process birth, path,
file length, modification time or version changes.

Known live evidence is for this PC's QQMusic.dll22.71, SHA-256
`0108E68BEDA8B0AF61A71911519FA4FEB5DF02417D32F4A0993868E5157624BE`.
Other versions are not claimed tested. Unknown, ambiguous or mismatched layouts
return no identity; this is a private compatibility layout, not a Tencent API.

Synthetic PE/layout tests are in
`tests/MiPlay.Windows.Lyrics.Tests/QqNativeIdentityTests.cs`. They do not read QQ.
Public layout attribution and the retained MIT license are in
`src/MiPlay.Windows/Media/Lyrics/ThirdParty/QQIdentity-*.txt`.
