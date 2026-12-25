// Read through the site grant, not the admin API. Never reuse a previous
// account when the connection is lost or the device is no longer approved.
const badge = document.getElementById("badge");
const account = document.getElementById("account");
const code = document.getElementById("code");
let timer;
let pending;
let channel, retry, revision = 0, probeId = 0;

// Only this granted site can supply the session, probes and test bytes.
async function request(path, signal) {
  const response = await fetch(path, { mode: "same-origin", redirect: "error", cache: "no-store", signal });
  if (response.status === 403) location.reload();
  if (!response.ok) throw new Error("Request failed");
  return response;
}

function show(label, style, session) {
  if (badge.textContent !== label) badge.textContent = label;
  badge.className = style;
  account.textContent = session?.account ?? "—";
  code.textContent = session?.code ?? "—";
}

function update(session) {
  if (session.account) show("Signed in", "in", session);
  else show("Signed out", "out");
}

async function check() {
  clearTimeout(timer);
  if (pending || document.hidden) return;
  const version = revision;
  const controller = pending = new AbortController();
  const timeout = setTimeout(() => controller.abort(), 5000);
  let ok = false;
  try {
    const result = await request("/session", controller.signal);
    const session = await result.json();
    ok = true;
    // An older manual check must not overwrite a newer push.
    if (revision === version) update(session);
  } catch {
    if (revision === version) show("Reconnecting…", "out");
  } finally {
    clearTimeout(timeout);
    if (pending === controller) pending = null;
  }
  if (revision === version && !document.hidden && (!ok || channel?.readyState !== WebSocket.OPEN))
    timer = setTimeout(check, 1500);
}

function disconnect() {
  revision++;
  clearTimeout(timer);
  clearTimeout(retry);
  pending?.abort();
  pending = null;
  const socket = channel;
  channel = null;
  socket?.close();
}

function connect() {
  if (document.hidden) { disconnect(); return; }
  if (channel) return;
  clearTimeout(timer);
  clearTimeout(retry);
  const socket = channel = new WebSocket((location.protocol === "https:" ? "wss://" : "ws://") +
    location.host + "/session/live");
  socket.binaryType = "arraybuffer";
  // Recheck the grant over HTTP if an intermediary blocks the upgrade.
  timer = setTimeout(check, 1500);
  socket.onmessage = event => {
    if (socket !== channel || typeof event.data !== "string") return;
    revision++;
    clearTimeout(timer);
    update(JSON.parse(event.data));
  };
  socket.onclose = () => {
    if (socket !== channel) return;
    disconnect();
    show("Reconnecting…", "out");
    void check();
    retry = setTimeout(connect, 10000);
  };
}
document.addEventListener("visibilitychange", connect);
window.addEventListener("pageshow", connect);
window.addEventListener("pagehide", disconnect);
document.getElementById("check").addEventListener("click", async event => {
  event.preventDefault();
  const link = event.currentTarget;
  link.setAttribute("aria-busy", "true");
  await check();
  link.removeAttribute("aria-busy");
});

const panel = document.getElementById("network-test");
const button = document.getElementById("run");
const label = button.querySelector("span");
const result = document.getElementById("result");
const progress = panel.querySelector("progress");
const latency = document.getElementById("latency");
const socketRtt = document.getElementById("socket-rtt");
const socketDetail = document.getElementById("socket-detail");
const jitter = document.getElementById("jitter");
const speed = document.getElementById("speed");
const rate = document.getElementById("rate");
const range = document.getElementById("range");
const quality = document.getElementById("quality");
const probes = 35;
const warmups = 4;
const windows = 7;
const windowMs = 800;
const MiB = 1024 * 1024;
const partBytes = Number(panel.dataset.partMib) * MiB;
const maxRequests = Math.floor(1024 * MiB / partBytes);
// Leave room under 1 GiB for chunks crossing a sample boundary.
const windowBytes = 120 * MiB;
let active;

function median(values) {
  const sorted = [...values].sort((a, b) => a - b);
  const mid = Math.floor(sorted.length / 2);
  return sorted.length % 2 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
}

// Local baseline only: rAF runs before paint, not when the monitor displays
// the pixels. Don't include a suspended tab or count two taps in one frame.
const tap = document.getElementById("tap");
const samples = [];
let scheduled = 0;
tap.disabled = false;
tap.addEventListener("click", event => {
  if (document.hidden || scheduled) return;
  const started = event.timeStamp;
  scheduled = requestAnimationFrame(() => {
    scheduled = 0;
    const ms = Math.max(0, performance.now() - started);
    if (document.hidden) return;
    samples.push(ms);
    if (samples.length > 9) samples.shift();
    tap.classList.toggle("lit");
    document.getElementById("local-ms").textContent = ms.toFixed(1);
    document.getElementById("local-summary").textContent =
      "Median " + median(samples).toFixed(1) + " ms · Last " + samples.length + (samples.length === 1 ? " tap" : " taps");
  });
});
document.addEventListener("visibilitychange", () => {
  if (document.hidden) {
    cancelAnimationFrame(scheduled);
    scheduled = 0;
  }
});

// Time a persistent connection separately from the HTTP samples. Never
// include the handshake, simultaneous downloads or an earlier run's reply.
async function measureSocket(signal) {
  const socket = channel;
  if (socket?.readyState !== WebSocket.OPEN) return null;
  const samples = [];
  result.textContent = "Measuring WebSocket round trips…";
  return new Promise(resolve => {
    let start, count = 0;
    const timeout = setTimeout(finish, 8000);
    function finish() {
      clearTimeout(timeout);
      signal.removeEventListener("abort", finish);
      socket.removeEventListener("message", receive);
      socket.removeEventListener("close", finish);
      resolve(samples.length === 15 ? median(samples) : null);
    }
    function send() {
      if (signal.aborted || socket.readyState !== WebSocket.OPEN) return finish();
      probeId = (probeId + 1) >>> 0;
      const message = Uint32Array.of(probeId);
      start = performance.now();
      socket.send(message);
    }
    function receive({ data }) {
      if (data.byteLength !== 4 || new Uint32Array(data)[0] !== probeId) return;
      if (++count > 2) samples.push(performance.now() - start);
      if (samples.length === 15) finish();
      else send();
    }
    signal.addEventListener("abort", finish);
    socket.addEventListener("message", receive);
    socket.addEventListener("close", finish);
    send();
  });
}

async function measureLatency(signal) {
  const wallTimes = [];
  const url = new URL("/network/ping", location.origin).href;
  // This dedicated page also polls the login. Make room for a full new run
  // even after the browser's resource timing buffer has filled up.
  performance.clearResourceTimings();
  result.textContent = "Warming up the connection…";
  for (let i = 0; i < warmups + probes; i++) {
    signal.throwIfAborted();
    const stop = AbortSignal.any([signal, AbortSignal.timeout(3000)]);
    const start = performance.now();
    const response = await request(url, stop);
    if (response.status !== 204) throw new Error("Invalid probe");
    if (i >= warmups) {
      wallTimes.push(performance.now() - start);
      result.textContent = `Measuring latency · ${wallTimes.length} of ${probes}`;
      progress.value = 25 * wallTimes.length / probes;
    }
    // Short sequential bursts keep the socket hot. Space the groups out
    // instead of letting a single busy instant dominate the whole result.
    if (i >= warmups && wallTimes.length % 5 === 0)
      await new Promise(resolve => setTimeout(resolve, 160));
  }

  // Measure from the network stack sending the request to the first byte.
  // fetch() wall time can include browser queues and a delayed JS callback.
  // Never combine the two clocks in a single jitter or latency estimate.
  signal.throwIfAborted();
  const entries = performance.getEntriesByName(url, "resource").slice(warmups)
    .filter(e => e.requestStart > 0 && e.responseStart >= e.requestStart);
  const precise = entries.length > 0;
  const times = precise ? entries.map(e => e.responseStart - e.requestStart) : wallTimes;
  if (times.length < probes * .9) throw new Error("Incomplete timing data");
  const rtt = median(times);
  let changes = 0;
  for (let i = 1; i < times.length; i++) changes += Math.abs(times[i] - times[i - 1]);
  times.sort((a, b) => a - b);
  const low = times[Math.floor(times.length * .1)];
  const high = times[Math.floor(times.length * .9)];
  latency.textContent = rtt.toFixed(1);
  jitter.textContent = (changes / (times.length - 1)).toFixed(2);
  return { low, high, rtt, precise, count: times.length };
}

function displaySpeed(mbps) {
  return mbps.toFixed(mbps < 10 ? 2 : mbps < 1000 ? 1 : 0);
}

async function measureDownload(signal) {
  result.textContent = "Warming up the download…";
  const finished = new AbortController();
  const stop = AbortSignal.any([signal, finished.signal, AbortSignal.timeout(10000)]);
  const rates = [];
  let parts = 0;
  let bytes = 0;
  let lastBytes = 0;
  let lastTime;
  const start = performance.now();
  let warmed = false;

  function record(size) {
    bytes += size;
    const now = performance.now();
    lastTime ??= now;
    const elapsed = now - lastTime;
    const received = bytes - lastBytes;
    if (elapsed < windowMs && received < windowBytes) return;

    if (warmed) {
      rates.push(received * 8 / (elapsed * 1000));
      const mbps = median(rates);
      speed.textContent = displaySpeed(mbps);
      rate.textContent = "Median · " + (mbps / 8).toFixed(2) + " MB/s";
    }
    // The first window accounts for TCP slow start and is never scored.
    warmed = true;
    lastBytes = bytes;
    lastTime = now;
    if (rates.length === windows) {
      finished.abort();
      return;
    }
    progress.value = 25 + 75 * (rates.length + 1) / (windows + 1);
    result.textContent = `Measuring download · ${rates.length + 1} of ${windows}`;
  }

  // Both streams share one clock and byte counter. Switching to the next
  // bounded response on one stream doesn't idle the other connection.
  async function receive() {
    while (parts < maxRequests && !stop.aborted) {
      const response = await request("/network/download?part=" + ++parts, stop);
      if (response.status !== 200 || Number(response.headers.get("Content-Length")) !== partBytes ||
          response.headers.get("Content-Type") !== "application/octet-stream" ||
          response.headers.has("Content-Encoding")) throw new Error("Invalid download");
      const reader = response.body.getReader();
      while (!stop.aborted) {
        const { value, done } = await reader.read();
        if (done) break;
        stop.throwIfAborted();
        record(value.byteLength);
      }
    }
  }

  try {
    await Promise.all([receive(), receive()]);
  } catch (error) {
    if (!finished.signal.aborted) throw error;
  } finally {
    finished.abort();
  }
  signal.throwIfAborted();
  if (rates.length !== windows) throw new Error("Incomplete sample");
  return { low: Math.min(...rates), high: Math.max(...rates), mbps: median(rates),
    bytes, seconds: (lastTime - start) / 1000 };
}

function report(ping, download) {
  const latencyVaries = ping.high - ping.low > Math.max(1, ping.rtt * .5);
  const speedVaries = download.high - download.low > download.mbps * .25;
  result.textContent = `Complete · ${ping.count} probes · ${windows} download samples` +
    ` · ${(download.bytes / MiB).toFixed(1)} MiB in ${download.seconds.toFixed(2)} s including warm-up`;
  range.textContent = `${ping.precise ? "HTTP RTT" : "Browser timing"} (P10–P90): ${ping.low.toFixed(1)}–${ping.high.toFixed(1)} ms` +
    ` · Download range: ${displaySpeed(download.low)}–${displaySpeed(download.high)} Mbps`;
  if (latencyVaries || speedVaries) {
    const metric = latencyVaries && speedVaries ? "Latency and speed" : latencyVaries ? "Latency" : "Speed";
    quality.textContent = metric + " varied during this test. Pause other transfers and try again.";
  }
  result.className = "success";
}

result.textContent = `${probes} HTTP probes · 15 WebSocket probes · ${windows} download samples · Up to 1 GiB per test`;
button.disabled = false;
button.addEventListener("click", async () => {
  if (active) {
    active.abort(new Error("Test stopped."));
    return;
  }
  active = new AbortController();
  panel.classList.add("running");
  label.textContent = "Stop test";
  result.className = "";
  range.textContent = quality.textContent = "";
  latency.textContent = socketRtt.textContent = jitter.textContent = speed.textContent = "—";
  socketDetail.textContent = "Message round trip";
  rate.textContent = "Server to device";
  progress.value = 0;
  progress.hidden = false;
  try {
    const ping = await measureLatency(active.signal);
    const ms = await measureSocket(active.signal);
    active.signal.throwIfAborted();
    if (ms !== null) socketRtt.textContent = ms.toFixed(2);
    socketDetail.textContent = ms !== null ? "Median · 15 messages" : "Socket unavailable";
    const download = await measureDownload(active.signal);
    report(ping, download);
  } catch (error) {
    speed.textContent = "—";
    rate.textContent = "Server to device";
    result.className = active.signal.aborted ? "" : "error";
    result.textContent = active.signal.aborted ? active.signal.reason.message :
      error.name === "TimeoutError" ? "Test timed out. Try again." : "Test failed. Check your connection and try again.";
  } finally {
    active = null;
    panel.classList.remove("running");
    progress.hidden = true;
    label.textContent = "Run again";
  }
});
window.addEventListener("pagehide", () => active?.abort());
document.addEventListener("visibilitychange", () => {
  if (document.hidden) active?.abort(new Error("Test stopped. Keep this tab visible during the test."));
});
