"use strict";

const button = document.querySelector("#listen");
const status = document.querySelector("#status");
const player = document.querySelector("#stream");
const diagnostics = document.querySelector("#diagnostics");
const targetRow = document.querySelector("#target-row");
const targetHelp = document.querySelector("#target-help");
const target = document.querySelector("#target");
const statistics = Object.fromEntries(["jitter", "loss", "buffer"].map(name => [name, document.getElementById(name)]));
const secret = location.hash.slice(1);
let connection;
let sessionId;
let disconnectTimer;
let statsTimer;
let previousReport;

const savedTarget = document.cookie.match(/(?:^|;\s*)miplay-buffer-target=(auto|20|40|60|100|150|200)(?:;|$)/)?.[1];
target.value = savedTarget ?? "auto";

function updateTarget() {
  const receiver = connection?.getReceivers().find(item => item.track?.kind === "audio");
  const supported = receiver && "jitterBufferTarget" in receiver;
  targetRow.hidden = targetHelp.hidden = !supported;
  if (supported) receiver.jitterBufferTarget = target.value === "auto" ? null : Number(target.value);
}

target.addEventListener("change", () => {
  // Host-only cookie retains only the preference when the desktop chooses a new port.
  document.cookie = `miplay-buffer-target=${target.value}; Max-Age=31536000; Path=/; SameSite=Strict`;
  updateTarget();
});

async function readStats(peer) {
  if (!diagnostics.open || connection !== peer) return;
  const report = Array.from((await peer.getStats()).values()).find(item =>
    item.type === "inbound-rtp" && (item.kind === "audio" || item.mediaType === "audio"));
  if (!report || connection !== peer) return;
  const { jitter, packetsReceived, packetsLost, jitterBufferDelay, jitterBufferEmittedCount } = report;
  const received = packetsReceived - (previousReport?.packetsReceived ?? 0);
  const lost = Math.max(0, packetsLost - (previousReport?.packetsLost ?? 0));
  const emitted = jitterBufferEmittedCount - (previousReport?.jitterBufferEmittedCount ?? 0);
  const delay = jitterBufferDelay - (previousReport?.jitterBufferDelay ?? 0);
  previousReport = report;
  statistics.jitter.textContent = Number.isFinite(jitter) ? `${(jitter * 1000).toFixed(1)} ms` : "—";
  statistics.loss.textContent = received + lost > 0 ? `${(lost * 100 / (received + lost)).toFixed(1)}%` : "—";
  statistics.buffer.textContent = emitted > 0 && Number.isFinite(delay) ? `${(delay * 1000 / emitted).toFixed(1)} ms` : "—";
}

function release(id) {
  if (!id) return;
  fetch(`/session/${encodeURIComponent(id)}`, {
    method: "DELETE", headers: { Authorization: `Bearer ${secret}` }, keepalive: true
  }).catch(() => {});
}

function stop(message) {
  clearTimeout(disconnectTimer);
  clearInterval(statsTimer);
  previousReport = undefined;
  const active = connection;
  connection = undefined;
  active?.close();
  release(sessionId);
  sessionId = undefined;
  player.pause();
  player.srcObject = null;
  player.hidden = true;
  diagnostics.hidden = true;
  for (const statistic of Object.values(statistics)) statistic.textContent = "—";
  button.disabled = false;
  button.textContent = "开始收听";
  status.textContent = message;
}

function gather(peer) {
  if (peer.iceGatheringState === "complete") return Promise.resolve();
  return new Promise(resolve => {
    function done() {
      clearTimeout(deadline);
      peer.removeEventListener("icegatheringstatechange", onState);
      resolve();
    }
    function onState() { if (peer.iceGatheringState === "complete") done(); }
    const deadline = setTimeout(done, 3000);
    peer.addEventListener("icegatheringstatechange", onState);
  });
}

async function listen() {
  button.disabled = true;
  status.textContent = "正在连接电脑…";
  const peer = new RTCPeerConnection({ iceServers: [] });
  connection = peer;
  let ready;
  try {
    player.srcObject = new MediaStream();
    ready = new Promise(resolve => {
      peer.ontrack = event => {
        if (connection === peer) player.srcObject.addTrack(event.track);
        resolve();
      };
    });
    peer.onconnectionstatechange = () => {
      if (connection !== peer) return;
      clearTimeout(disconnectTimer);
      if (peer.connectionState === "connected") status.textContent = "已连接 · 正在收听";
      if (peer.connectionState === "failed" || peer.connectionState === "closed") stop("连接已结束，可以重新收听。");
      if (peer.connectionState === "disconnected") disconnectTimer = setTimeout(() => {
        if (connection === peer) stop("连接已中断，可以重新收听。");
      }, 4000);
    };
    peer.addTransceiver("audio", { direction: "recvonly" });
    await peer.setLocalDescription(await peer.createOffer());
    await gather(peer);
    if (connection !== peer) return;
    const response = await fetch("/session", {
      method: "POST",
      headers: { Authorization: `Bearer ${secret}`, "Content-Type": "application/sdp" },
      body: peer.localDescription.sdp,
      signal: AbortSignal.timeout(10_000)
    });
    if (!response.ok) {
      const reason = {
        400: "该浏览器未能协商立体声 Opus。",
        401: "链接已失效，请重新扫描电脑上的二维码。",
        403: "请使用同一局域网内的另一台设备收听。",
        429: "收听人数已达上限，稍后重试。"
      }[response.status];
      throw new Error(reason ?? "电脑无法建立音频连接，检查局域网后重试。");
    }
    const answer = await response.json();
    if (connection !== peer) { release(answer.id); return; }
    sessionId = answer.id;
    await peer.setRemoteDescription({ type: "answer", sdp: answer.sdp });
    await Promise.race([ready, new Promise(resolve => setTimeout(resolve, 1500))]);
    if (connection !== peer) return;
    player.hidden = false;
    diagnostics.hidden = false;
    updateTarget();
    statsTimer = setInterval(() => readStats(peer).catch(() => {}), 1000);
    button.textContent = "停止收听";
    button.disabled = false;
    player.play().catch(() => { if (connection === peer) status.textContent = "请点下方播放按钮。"; });
    disconnectTimer = setTimeout(() => {
      if (connection === peer && peer.connectionState !== "connected") stop("连接超时，可以重新收听。");
    }, 10_000);
  } catch (error) {
    if (connection === peer) stop(error.message || "连接失败，请稍后重试。");
  }
}

if (!/^[a-f0-9]{48}$/.test(secret)) {
  status.textContent = "请打开电脑分享的完整链接，或扫描二维码。";
  button.disabled = true;
} else if (typeof RTCPeerConnection !== "function") {
  status.textContent = "此浏览器不支持 WebRTC 音频。";
  button.disabled = true;
} else {
  button.addEventListener("click", () => connection ? stop("已停止收听") : void listen());
  addEventListener("pagehide", () => { if (connection) stop("已停止收听"); });
}
