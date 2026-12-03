import Foundation

var checks = 0
func check(_ condition: Bool, _ message: String) {
    checks += 1
    guard condition else { fatalError("QQ synthetic check failed: " + message) }
}
func frame(_ value: [String: Any]) -> Data { try! JSONSerialization.data(withJSONObject: value) }
func decode(_ kind: String, _ value: [String: Any]) -> QQMusicLyricsEvent? {
    QQMusicLyricsProtocol.decodeLine(frame(["notify": kind, "data": value]))
}
let track = QQMusicLyricsTrack(title: "Synthetic A", artist: "Artist", album: "Album", durationMilliseconds: 120000)
let other = QQMusicLyricsTrack(title: "Synthetic B", artist: "Artist", album: "Album", durationMilliseconds: 120000)
func song(_ value: QQMusicLyricsTrack) -> QQMusicLyricsSong {
    QQMusicLyricsSong(title: value.title, artist: value.artist, album: value.album)
}
func line(_ start: Int64 = 10000, text: String = "Synthetic line", length: Int64 = 2000) -> QQMusicLyricsLine {
    QQMusicLyricsLine(text: text, words: [QQMusicLyricsWord(text: "Synthetic", startMilliseconds: start, durationMilliseconds: length)])
}
func ready(_ value: QQMusicLyricsTrack = track, position: Int64 = 10000) -> QQMusicLyricsState {
    var state = QQMusicLyricsState()
    state.setExpected(track: value, positionMilliseconds: position, playing: true, at: 1)
    state.receive(.song(song(value)), at: 1)
    state.receive(.lyric(line(0, text: "Cached old cue")), at: 1)
    state.receive(.progress(playtimeMilliseconds: position, durationMilliseconds: value.durationMilliseconds), at: 1)
    return state
}

let registration = try! JSONSerialization.jsonObject(with: QQMusicLyricsProtocol.loginFrame.dropLast()) as! [String: Any]
check(registration["cmd"] as? String == "login" && registration.count == 2, "only observation registration is emitted")
check((registration["params"] as? [String: String]) == ["appName":"MiPlay", "appKey":"miplay-readonly-lyrics"], "registration uses caller label, no account data")
check(QQMusicLyricsProtocol.loginFrame.last == 10, "registration is newline framed")
check(QQMusicLyricsProtocol.decodeLine(frame(["reply":"login","code":0])) == .loginReply(0), "login acknowledgement")
check(QQMusicLyricsProtocol.decodeLine(frame(["reply":"login","code":true])) == nil, "boolean is not login result number")
check(decode("song", ["title":"A","singer":"B","album":"C","picurl":"unused"]) == .song(QQMusicLyricsSong(title:"A",artist:"B",album:"C")), "song observer ignores artwork URL")
check(decode("song", ["title":"","singer":"B","album":"C"]) == nil, "empty title is not coherent song")
check(decode("song", ["title":"A","singer":12,"album":"C"]) == nil, "metadata types")
check(decode("song", ["title":"A\0","singer":"B","album":"C"]) == nil, "embedded nul metadata")
check(decode("song", ["title":String(repeating:"字",count:1500),"singer":"B","album":"C"]) == nil, "metadata budget counts UTF8 bytes")
check(decode("progress", ["playtime":12345,"duration":120000]) == .progress(playtimeMilliseconds:12345,durationMilliseconds:120000), "millisecond progress retained")
for invalid: Any in [true, "1000", -1, 1.5, NSNull()] {
    check(decode("progress", ["playtime":invalid,"duration":120000]) == nil, "invalid progress value rejected")
}
check(decode("progress", ["playtime":0,"duration":0]) == nil, "zero track length")
check(decode("progress", ["playtime":122001,"duration":120000]) == nil, "progress beyond track allowance")
check(decode("progress", ["playtime":0,"duration":86400001]) == nil, "unbounded track")
check(decode("status", ["value":4]) == .status(4), "status observer value")
check(decode("status", ["value":false]) == nil, "status boolean rejected")
check(decode("volume", ["volume":0.5]) == nil, "volume is never acted on")
check(decode("unknown", ["value":"unused"]) == nil, "unknown notification ignored")
let word: [String: Any] = ["text":"part","start":10000,"duration":2000]
check(decode("lyric", ["text":"Shown text","karaoke":[word]]) == .lyric(QQMusicLyricsLine(text:"Shown text",words:[QQMusicLyricsWord(text:"part",startMilliseconds:10000,durationMilliseconds:2000)])), "QQ display text need not equal joined word text")
let zeroWord: [String: Any] = ["text":"Synthetic translation", "start":10000, "duration":0]
let zeroLine = QQMusicLyricsLine(text:"Synthetic display", words:[QQMusicLyricsWord(text:"Synthetic translation", startMilliseconds:10000, durationMilliseconds:0)])
check(decode("lyric", ["text":"Synthetic display","karaoke":[zeroWord]]) == .lyric(zeroLine),
      "QQ zero-duration word remains numeric zero rather than being rejected or extended")
var boolDuration = zeroWord; boolDuration["duration"] = false
check(decode("lyric", ["text":"Synthetic display","karaoke":[boolDuration]]) == nil,
      "false is not a numeric zero-duration word")
check(decode("lyric", ["text":""]) == .lyric(QQMusicLyricsLine(text:"",words:[])), "empty cue is explicit clear")
check(decode("lyric", ["text":"untimed"]) == .lyric(QQMusicLyricsLine(text:"untimed",words:[])), "untimed text does not acquire invented word time")
check(decode("lyric", ["text":"A","karaoke":[:]]) == nil, "karaoke must be array")
var invalidWord = word; invalidWord["start"] = true
check(decode("lyric", ["text":"A","karaoke":[invalidWord]]) == nil, "word time boolean rejected")
invalidWord = word; invalidWord["duration"] = -1
check(decode("lyric", ["text":"A","karaoke":[invalidWord]]) == nil, "negative word duration")
invalidWord = word; invalidWord["duration"] = Int64.max
check(decode("lyric", ["text":"A","karaoke":[invalidWord]]) == nil, "huge word duration")
check(decode("lyric", ["text":"A\u{1b}","karaoke":[word]]) == nil, "control text rejected")
check(decode("lyric", ["text":String(repeating:"字",count:5000),"karaoke":[word]]) == nil, "lyric UTF8 bound")
check(decode("lyric", ["text":"A","karaoke":Array(repeating:word,count:2049)]) == nil, "word count bound")
check(QQMusicLyricsProtocol.decodeLine(Data([0xff,0xfe])) == nil, "invalid UTF8 JSON rejected")
check(QQMusicLyricsProtocol.decodeLine(Data(repeating:65,count:QQMusicLyricsProtocol.maxFrameBytes+1)) == nil, "complete JSON frame bound")

let unicode = frame(["notify":"lyric","data":["text":"中文 line","karaoke":[]]])
var framer = QQMusicLyricsFramer(), frames: [Data] = []
var stream = unicode; stream.append(contentsOf:[13,10,10]); stream.append(contentsOf:Data("{}\n".utf8))
for byte in stream { frames += try framer.append(Data([byte])) }
check(frames == [unicode,Data("{}".utf8)], "split UTF8, CRLF, empty lines and coalesced frames")
var exact = QQMusicLyricsFramer()
check(try exact.append(Data(repeating:65,count:QQMusicLyricsFramer.maxFrameBytes)).isEmpty, "exact limit partial frame held")
check(try exact.append(Data([10])).first?.count == QQMusicLyricsFramer.maxFrameBytes, "exact limit full frame accepted")
var oversized = QQMusicLyricsFramer()
do { _ = try oversized.append(Data(repeating:65,count:QQMusicLyricsFramer.maxFrameBytes+1)); check(false,"oversized partial frame") }
catch QQMusicLyricsFramer.FrameError.tooLarge { check(true,"oversized partial frame rejected") }
check(try oversized.append(Data("{}\n".utf8)) == [Data("{}".utf8)], "oversize rejection releases buffered bytes")
var eof = QQMusicLyricsFramer(); _ = try eof.append(Data("partial".utf8)); eof.reset()
check(try eof.append(Data("{}\n".utf8)) == [Data("{}".utf8)], "EOF reset cannot prefix next connection")

var state = ready()
var zeroState = ready(); zeroState.receive(.lyric(zeroLine),at:1.1)
check(zeroState.lyrics == "[00:10.00]Synthetic display", "zero-duration word supplies its actual cue start")
zeroState.receive(.progress(playtimeMilliseconds:11000,durationMilliseconds:120000),at:2)
check(!zeroState.lyrics.isEmpty, "zero-duration cue is not immediately discarded at its starting timestamp")
zeroState.receive(.progress(playtimeMilliseconds:11501,durationMilliseconds:120000),at:2.6)
check(zeroState.lyrics.isEmpty, "zero-duration cue still expires at the existing window allowance")
check(state.lyrics.isEmpty, "initial cached cue never forwarded")
state.receive(.lyric(line()),at:1.1)
check(state.lyrics == "[00:10.00]Synthetic line", "direct word start forms exact LRC time")
state.receive(.progress(playtimeMilliseconds:10500,durationMilliseconds:120000),at:1.5)
check(state.lyrics == "[00:10.00]Synthetic line", "progress notifications do not republish cue content")
state.receive(.status(4),at:2)
state.setExpected(track:track,positionMilliseconds:10500,playing:false,at:100)
check(state.lyrics == "[00:10.00]Synthetic line", "pause does not advance lyric or clear cue with wall time")
state.receive(.status(3),at:101)
state.receive(.progress(playtimeMilliseconds:11000,durationMilliseconds:120000),at:101)
check(!state.lyrics.isEmpty, "resume retains correctly positioned cue")
state.receive(.progress(playtimeMilliseconds:14001,durationMilliseconds:120000),at:104.1)
check(state.lyrics.isEmpty, "word window expires without fabricating an ending timestamp")

state = ready(); state.receive(.lyric(line()),at:1.1)
state.receive(.progress(playtimeMilliseconds:30000,durationMilliseconds:120000),at:1.2)
check(state.lyrics.isEmpty, "forward seek clears old cue immediately")
state.receive(.lyric(line(30000,text:"After seek")),at:1.2)
check(state.lyrics.isEmpty, "old system anchor does not confirm large seek yet")
state.setExpected(track:track,positionMilliseconds:30000,playing:true,at:1.3)
check(state.lyrics == "[00:30.00]After seek", "fresh system position confirms same direct source after seek")
state.receive(.progress(playtimeMilliseconds:5000,durationMilliseconds:120000),at:1.4)
check(state.lyrics.isEmpty, "backward seek clears old cue")
state.setExpected(track:track,positionMilliseconds:5000,playing:true,at:1.5)
state.receive(.lyric(line(5000,text:"Earlier line")),at:1.6)
check(state.lyrics == "[00:05.00]Earlier line", "earlier direct cue needs no inferred time")

state.receive(.song(song(other)),at:2)
check(state.lyrics.isEmpty, "new recording clears cue before system metadata catches up")
state.receive(.lyric(line(0,text:"Old initial sync")),at:2)
state.receive(.progress(playtimeMilliseconds:1000,durationMilliseconds:120000),at:2)
state.receive(.lyric(line(0,text:"Other song")),at:2.1)
check(state.lyrics.isEmpty, "another recording cannot attach lyrics to expected track")
state.setExpected(track:other,positionMilliseconds:1000,playing:true,at:2.2)
state.receive(.lyric(line(0,text:"Other song")),at:2.3)
check(state.lyrics == "[00:00.00]Other song", "new expected recording accepts only its direct stream")
state.receive(.song(song(other)),at:3)
check(state.lyrics.isEmpty, "repeat with identical metadata still creates recording boundary")
state.receive(.progress(playtimeMilliseconds:0,durationMilliseconds:120000),at:3)
state.receive(.lyric(line(0,text:"Cached repeat")),at:3)
check(state.lyrics.isEmpty, "first lyric after repeated song is also discarded")
state.receive(.lyric(line(0,text:"New repeat cue")),at:3.1)
check(state.lyrics == "[00:00.00]New repeat cue", "second fresh repeat cue accepted")

state = ready(); state.receive(.lyric(line()),at:1.1)
state.receive(.lyric(QQMusicLyricsLine(text:"",words:[])),at:1.2)
check(state.lyrics.isEmpty, "no-lyric notification clears last phrase")
state.receive(.lyric(QQMusicLyricsLine(text:"Untimed",words:[])),at:1.3)
check(state.lyrics.isEmpty && state.status.contains("时间轴"), "untimed text never receives made-up current position")
state.receive(.lyric(QQMusicLyricsLine(text:"Mixed\n显示",words:[QQMusicLyricsWord(text:"different word",startMilliseconds:10000,durationMilliseconds:2000)])),at:1.4)
check(state.lyrics == "[00:10.00]Mixed · 显示", "retain QQ wording and flatten newline to one source-timed cue")
state.receive(.lyric(QQMusicLyricsLine(text:"Bad order",words:[QQMusicLyricsWord(text:"a",startMilliseconds:11000,durationMilliseconds:10),QQMusicLyricsWord(text:"b",startMilliseconds:10000,durationMilliseconds:10)])),at:1.5)
check(state.lyrics.isEmpty, "descending word times rejected")
state.receive(.lyric(line(119000,text:"Over track",length:4000)),at:1.6)
check(state.lyrics.isEmpty, "word end cannot exceed separately observed duration allowance")
state.receive(.lyric(QQMusicLyricsLine(text:"Overflow",words:[QQMusicLyricsWord(text:"x",startMilliseconds:Int64.max,durationMilliseconds:Int64.max)])),at:1.7)
check(state.lyrics.isEmpty, "typed malformed event is bounded before time addition")

state = ready(); state.receive(.lyric(line()),at:1.1)
state.receive(.progress(playtimeMilliseconds:10000,durationMilliseconds:130000),at:1.2)
check(state.lyrics.isEmpty, "different-duration recording cannot keep prior cue")
state = ready(); state.receive(.progress(playtimeMilliseconds:10000,durationMilliseconds:121500),at:1.1)
state.receive(.lyric(line()),at:1.2)
check(!state.lyrics.isEmpty, "system-second rounding permits two-second duration tolerance")
state.disconnect()
check(state.lyrics.isEmpty && state.expectedTrack == track, "disconnect clears transport data but retains reconnection expectation")
state.receive(.lyric(line()),at:2)
check(state.lyrics.isEmpty, "late callback without song cannot resurrect old cue")
state.setExpected(track:nil,positionMilliseconds:nil,playing:false,at:2)
check(state.lyrics.isEmpty && state.expectedTrack == nil, "source disable clears expected and all lyrics")
state = ready(); state.receive(.lyric(line()),at:1.1); state.receive(.loginReply(1),at:2)
check(state.lyrics.isEmpty && state.status.contains("未接受"), "failed registration clears lyrics")
var order = QQMusicLyricsState(); order.setExpected(track:track,positionMilliseconds:10000,playing:true,at:1)
order.receive(.song(song(track)),at:1); order.receive(.lyric(line(0)),at:1)
order.receive(.lyric(line()),at:1.1)
check(order.lyrics.isEmpty, "fresh cue waits for coherent progress")
order.receive(.progress(playtimeMilliseconds:10000,durationMilliseconds:120000),at:1.2)
check(order.lyrics == "[00:10.00]Synthetic line", "coherent progress releases held fresh cue")
check(order.lyrics.utf8.count <= 16*1024, "single cue stays within sender transport budget")
// Whole-song readers must bind to a verified stream generation, independently
// of whether the current sentence is temporarily empty or seeking.
var identityState = ready()
check(identityState.verifiedSource, "metadata and duration verify a direct source")
check(identityState.currentLine == nil, "initial cached cue is never a full-cache anchor")
let originalRevision = identityState.sourceRevision
identityState.receive(.lyric(line()), at: 1.1)
check(identityState.currentLine == line(), "fresh validated line exposes original word timing")
identityState.receive(.song(song(track)), at: 2)
check(identityState.sourceRevision != originalRevision, "repeated song creates a new full-cache generation")
check(!identityState.verifiedSource && identityState.currentLine == nil, "song boundary clears old anchor and duration proof")
identityState.receive(.progress(playtimeMilliseconds: 10000, durationMilliseconds: 120000), at: 2)
check(identityState.verifiedSource, "new song duration must be independently observed")
identityState.receive(.lyric(line()), at: 2)
check(identityState.currentLine == nil, "new generation drops its first cached lyric")
identityState.receive(.lyric(line()), at: 2.1)
check(identityState.currentLine != nil, "second fresh event is eligible for exact cache verification")
let connectedRevision = identityState.sourceRevision
identityState.disconnect()
check(!identityState.verifiedSource && identityState.currentLine == nil, "disconnect revokes full-song source")
check(identityState.sourceRevision != connectedRevision, "reconnect cannot reuse old full-cache generation")
var durationIdentity = ready()
durationIdentity.receive(.progress(playtimeMilliseconds: 10000, durationMilliseconds: 125000), at: 2)
check(!durationIdentity.verifiedSource, "wrong duration cannot authorize full cache")
var differentIdentity = ready()
differentIdentity.setExpected(track: other, positionMilliseconds: 10000, playing: true, at: 2)
check(!differentIdentity.verifiedSource, "other system recording cannot authorize direct full cache")
print("QQ lyric protocol/state: \(checks) synthetic checks passed; no player data read")
