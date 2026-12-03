"""Observe QQ's statically verified newline-JSON transport, counts only.

One constant login registration frame is the entire outbound allowlist.
No player control, unknown command, account credential, lyric logging or URL use.
"""
import argparse
import collections
import hashlib
import json
import re
import socket
import subprocess
import time
from pathlib import Path

parser = argparse.ArgumentParser(description='Read QQ loopback lyric notifications; only one fixed observer registration is sent.')
parser.add_argument('--seconds', type=int, default=20)
parser.add_argument('--port', type=int, choices=[19443, 19444, 49200, 59300], default=19443)
args = parser.parse_args()
if not 1 <= args.seconds <= 120:
    parser.error('--seconds must be between 1 and 120')
output = Path(__file__).resolve().parents[2] / 'artifacts/tests/qq-transport/observation.json'
pids = subprocess.check_output(['pgrep', '-x', 'QQMusic'], text=True).splitlines()
verified = False
for pid in pids:
    executable = subprocess.check_output(['ps', '-p', pid, '-o', 'comm='], text=True).strip()
    if executable != '/Applications/QQMusic.app/Contents/MacOS/QQMusic':
        continue
    ports = subprocess.run(['lsof', '-nP', '-a', '-p', pid, f'-iTCP:{args.port}', '-sTCP:LISTEN', '-F', 'n'],
                           stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, check=False)
    if f'n127.0.0.1:{args.port}' in ports.stdout.splitlines():
        verified = True
        break
if not verified:
    raise SystemExit('QQ loopback listener ownership not verified; no connection attempted')

request = {'cmd': 'login', 'params': {'appName': 'MiPlayReadOnlyProbe', 'appKey': 'readonly-local-observer'}}
frame = (json.dumps(request, separators=(',', ':')) + '\n').encode()
summary = {'listenerOwnedByQQ': True, 'loopbackOnly': True, 'port': args.port,
           'seconds': args.seconds, 'outboundFrames': 0, 'outboundCommands': [],
           'controlCommandsSent': False, 'accountCredentialsRead': False,
           'lyricTextSaved': False, 'actualIDsSaved': False, 'artworkURLsSaved': False}
counts = collections.Counter()
schemas = collections.defaultdict(set)
lyric_shapes = []
line_fingerprints = set()
song_fingerprints = set()
progress_values = []
buf = b''
total = 0
with socket.create_connection(('127.0.0.1', args.port), timeout=2) as connection:
    connection.sendall(frame)
    summary['outboundFrames'] = 1
    summary['outboundCommands'] = ['login']
    connection.settimeout(.25)
    end = time.monotonic() + args.seconds
    while time.monotonic() < end:
        try:
            part = connection.recv(65536)
        except socket.timeout:
            continue
        if not part:
            summary['serverClosed'] = True
            break
        total += len(part)
        if total > 8 * 1024 * 1024:
            summary['boundedReadStopped'] = True
            break
        buf += part
        if len(buf) > 128 * 1024:
            summary['boundedFrameStopped'] = True
            break
        while b'\n' in buf:
            raw, buf = buf.split(b'\n', 1)
            try:
                event = json.loads(raw)
            except (ValueError, UnicodeError, RecursionError):
                counts['invalid_json'] += 1
                continue
            if not isinstance(event, dict):
                continue
            if event.get('reply') == 'login':
                summary['loginCode'] = event.get('code') if isinstance(event.get('code'), int) else None
                counts['login_reply'] += 1
                continue
            kind = event.get('notify')
            if kind not in ['song', 'status', 'lyric', 'progress', 'volume']:
                counts['other_notify'] += 1
                continue
            counts[kind] += 1
            data = event.get('data')
            if not isinstance(data, dict):
                continue
            schemas[kind].update(key for key in data if re.fullmatch('[A-Za-z_][A-Za-z_0-9]{0,63}', key))
            if kind == 'song':
                values = tuple(data.get(key, '') for key in ['title', 'singer', 'album'])
                song_fingerprints.add(hashlib.sha256(repr(values).encode()).digest())
            if kind == 'progress':
                progress_values.append({key: data[key] for key in ('playtime', 'duration')
                                        if isinstance(data.get(key), (int, float)) and not isinstance(data[key], bool)})
            if kind == 'lyric':
                text = data.get('text') if isinstance(data.get('text'), str) else ''
                if text:
                    line_fingerprints.add(hashlib.sha256(text.encode()).digest())
                words = data.get('karaoke') if isinstance(data.get('karaoke'), list) else []
                starts = [word.get('start') for word in words if isinstance(word, dict) and isinstance(word.get('start'), (int, float))]
                durations = [word.get('duration') for word in words if isinstance(word, dict) and isinstance(word.get('duration'), (int, float))]
                shape = {'textPresent': bool(text), 'textUTF8Bytes': len(text.encode()), 'karaokeWords': len(words),
                         'wordKeys': sorted({key for word in words if isinstance(word, dict) for key in word
                                             if re.fullmatch('[A-Za-z_][A-Za-z_0-9]{0,63}', key)})}
                if starts:
                    shape['wordStartRange'] = [min(starts), max(starts)]
                if durations:
                    shape['wordDurationRange'] = [min(durations), max(durations)]
                lyric_shapes.append(shape)
summary.update({'notificationCounts': dict(counts), 'dataKeys': {k: sorted(v) for k, v in schemas.items()},
                'uniqueLyricLines': len(line_fingerprints), 'uniqueSongs': len(song_fingerprints),
                'lyricShapes': lyric_shapes, 'receivedBytes': total,
                'progressFirst': progress_values[0] if progress_values else {},
                'progressLast': progress_values[-1] if progress_values else {},
                'connectionClosedByProbe': True})
output.parent.mkdir(parents=True, exist_ok=True)
output.write_text(json.dumps(summary, indent=2, sort_keys=True)+'\n')
print(json.dumps(summary, sort_keys=True))
