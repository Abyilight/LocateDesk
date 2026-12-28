import type { StreamMetrics, StreamPolicy } from "./stream-metrics";

type Point = { x: number; y: number };
type Receipt = { receipt: number; dispatchMs?: number; policy?: StreamPolicy };

// Only unpressed hover is replaceable. Give it one outstanding dispatch
// credit, so even a 240 Hz display can't fill the socket with obsolete moves.
// A missing optional receipt expires; never replay an input on timeout.
export class ViewerFeedback {
  private readonly stats: StreamMetrics;
  private readonly send: (type: string, data: object) => void;
  private serial = 0;
  private probe = 0;
  private probeAt = 0;
  private timer = 0;
  private move = 0;
  private sentAt = -Infinity;
  private pending: Point | undefined;
  private wake = 0;
  private lastSample = -Infinity;
  private readonly inputs = new Map<number, number>();
  enabled = false;

  constructor(stats: StreamMetrics, send: (type: string, data: object) => void) {
    this.stats = stats;
    this.send = send;
  }

  resume() {
    if (!this.enabled || this.timer || document.hidden) return;
    this.send("focus", { focused: document.hasFocus() });
    const sample = () => {
      if (document.hidden) return;
      this.probe = ++this.serial;
      this.probeAt = performance.now();
      this.send("probe", { tick: this.probe });
    };
    sample();
    this.timer = window.setInterval(sample, 2000);
  }

  pause() {
    clearInterval(this.timer);
    this.timer = this.probe = 0;
    this.reset();
  }

  reset() {
    this.cancelHover();
    this.move = 0;
    this.sentAt = this.lastSample = -Infinity;
    this.inputs.clear();
  }

  dispatch(type: string, data: object) {
    const now = performance.now();
    if (!this.enabled || now - this.lastSample < 200) return this.send(type, data);
    this.lastSample = now;
    if (this.inputs.size >= 16) this.inputs.delete(this.inputs.keys().next().value!);
    this.inputs.set(++this.serial, now);
    this.send(type, { ...data, tick: this.serial });
  }

  receipt({ receipt, dispatchMs, policy }: Receipt) {
    if (!this.enabled || document.hidden || !receipt) return;
    const now = performance.now();
    if (receipt === this.probe) {
      this.probe = 0;
      this.stats.probe(now - this.probeAt);
      if (policy) this.stats.policy(policy);
    } else if (receipt === this.move) {
      this.move = 0;
      clearTimeout(this.wake);
      this.wake = 0;
      this.flush();
    } else {
      const start = this.inputs.get(receipt);
      if (start === undefined) return;
      this.inputs.delete(receipt);
      this.stats.input(now - start, dispatchMs);
    }
  }

  cancelHover() {
    clearTimeout(this.wake);
    this.wake = 0;
    this.pending = undefined;
  }

  hover(point: Point) {
    this.pending = point;
    if (!this.wake) this.flush();
  }

  private flush() {
    if (!this.pending || document.hidden) return;
    const now = performance.now();
    const interval = this.move ? 250 : this.stats.busyMs >= 70 ? 33 : 16;
    const remaining = interval - (now - this.sentAt);
    if (remaining > 0) {
      this.wake = window.setTimeout(() => { this.wake = 0; this.flush(); }, Math.ceil(remaining));
      return;
    }
    this.sentAt = now;
    this.move = this.enabled ? ++this.serial : 0;
    this.send("move", this.move ? { ...this.pending, tick: this.move } : this.pending);
    this.pending = undefined;
  }
}
