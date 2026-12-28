// Bounded local history. The hot path stores just a duration and a timestamp;
// allocate and sort only when the user has the diagnostics panel open.
const capacity = 120, historyMs = 30_000;
class Timings {
  private values = new Float32Array(capacity);
  private times = new Float64Array(capacity);
  private next = 0;
  private count = 0;

  add(value: number, now: number) {
    if (!Number.isFinite(value) || value < 0) return;
    this.values[this.next] = value;
    this.times[this.next] = now;
    this.next = (this.next + 1) % capacity;
    if (this.count < capacity) this.count++;
  }

  percentile(now: number, fraction = .95) {
    const samples: number[] = [];
    for (let i = 0; i < this.count; i++)
      if (now - this.times[i]! <= historyMs) samples.push(this.values[i]!);
    samples.sort((a, b) => a - b);
    return samples[Math.ceil(fraction * samples.length) - 1];
  }
}

export type StreamPolicy = {
  level: number; reason: string; deliveryMs: number; intervalMs?: number; visible?: number;
};

export class StreamMetrics {
  start = performance.now();
  connected = 0;
  first = 0;
  server?: { prepare: number; navigation: number; capture: number };
  frames = 0;
  bytes = 0;
  patches = 0;
  decoded = 0;
  video = false;
  worker = false;
  staged = false;
  width = 0;
  height = 0;
  profile?: StreamPolicy;
  private gap = new Timings();
  private restore = new Timings();
  private decode = new Timings();
  private lag = new Timings();
  private roundTrip = new Timings();
  private jitter = new Timings();
  private response = new Timings();
  private dispatch = new Timings();
  private extra = new Timings();
  private lastDraw: number | undefined;
  private lastProbe: number | undefined;
  private probeAt = 0;
  private peakLag = 0;
  private peakAt = 0;

  draw(video: boolean, width?: number, height?: number) {
    const now = performance.now();
    if (!this.frames++) this.first = now - this.start;
    if (!document.hidden && this.lastDraw !== undefined && this.video === video) {
      const gap = now - this.lastDraw;
      // The gateway deliberately sends nothing on an unchanged page.
      if (gap <= 500) this.gap.add(gap, now);
    }
    this.lastDraw = document.hidden ? undefined : now;
    this.video = video;
    if (width && height) { this.width = width; this.height = height; }
  }

  picture(restoreMs: number, decodeDrawMs: number, width: number, height: number, worker: boolean, staged = false) {
    this.decoded = decodeDrawMs;
    this.width = width;
    this.height = height;
    this.worker = worker;
    this.staged = staged;
    if (document.hidden) return;
    const now = performance.now();
    this.restore.add(restoreMs, now);
    this.decode.add(decodeDrawMs, now);
  }

  probe(rttMs: number) {
    if (document.hidden || !Number.isFinite(rttMs) || rttMs < 0) return;
    const now = performance.now();
    if (this.lastProbe !== undefined && now - this.probeAt <= historyMs)
      this.jitter.add(Math.abs(rttMs - this.lastProbe), now);
    this.lastProbe = rttMs;
    this.probeAt = now;
    this.roundTrip.add(rttMs, now);
  }

  input(ms: number, serverMs?: number) {
    if (document.hidden) return;
    const now = performance.now();
    this.response.add(ms, now);
    if (serverMs !== undefined) {
      this.dispatch.add(serverMs, now);
      if (this.lastProbe !== undefined && now - this.probeAt <= 5000)
        this.extra.add(Math.max(0, ms - serverMs - this.lastProbe), now);
    }
  }

  policy(profile: StreamPolicy) { this.profile = profile; }

  get busyMs() {
    return performance.now() - this.peakAt <= 2000 ? Math.round(this.peakLag) : 0;
  }

  takeBusyMs() {
    // Feed a stall back only once, not once for each picture in a burst.
    const peak = this.busyMs;
    this.peakLag = 0;
    return peak;
  }

  startMonitoring() {
    // Timer drift samples the local event loop without requesting paints,
    // reading pixels or recording URLs, input values or task attribution.
    let timer = 0;
    const visibility = () => {
      clearInterval(timer);
      this.lastDraw = this.lastProbe = undefined;
      this.peakLag = 0;
      if (document.hidden) return;
      let previous = performance.now();
      timer = window.setInterval(() => {
        if (document.hidden) return;
        const now = performance.now(), lag = Math.max(0, now - previous - 250);
        previous = now;
        this.lag.add(lag, now);
        if (now - this.peakAt > 2000 || lag > this.peakLag) {
          this.peakLag = lag;
          this.peakAt = now;
        }
      }, 250);
    };
    visibility();
    document.addEventListener("visibilitychange", visibility);
    return () => {
      document.removeEventListener("visibilitychange", visibility);
      clearInterval(timer);
    };
  }

  recent() {
    const now = performance.now();
    return {
      restore: this.restore.percentile(now), decode: this.decode.percentile(now),
      gap: this.gap.percentile(now), lag: this.lag.percentile(now, 1),
      rtt: this.roundTrip.percentile(now, .5), jitter: this.jitter.percentile(now),
      response: this.response.percentile(now), dispatch: this.dispatch.percentile(now),
      extra: this.extra.percentile(now)
    };
  }
}
