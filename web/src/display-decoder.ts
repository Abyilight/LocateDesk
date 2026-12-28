import { FrameDelta, isPatch } from "./frame-delta";
import type { Reply, Request } from "./display-worker";

type Packet = { data: ArrayBuffer | Blob; sequence: number; patch: boolean };
type Picture = { bitmap: ImageBitmap; sequence: number; restoreMs: number; decodeMs: number; worker: boolean; staged: boolean };

export class DisplayDecoder {
  private readonly delta = new FrameDelta();
  private readonly queue: Packet[] = [];
  private readonly paint: (picture: Picture) => void;
  private readonly failed: () => void;
  private generation = 0;
  private busy = false;
  private closed = false;
  private worker: Worker | undefined;
  private ready = false;
  private slowDraws = 0;
  private baseline = 0;
  private trial = 0;
  private trialCost = 0;
  private reply: ((result: Reply | null) => void) | undefined;

  constructor(paint: (picture: Picture) => void, failed: () => void) {
    this.paint = paint;
    this.failed = failed;
    // Resolve against the versioned bundle, not the website path. An admin
    // preview uses /assets/ and a viewer uses /.locatedesk/.
    try {
      const url = new URL("display-worker.js", import.meta.url);
      url.search = new URL(import.meta.url).search;
      const worker = this.worker = new Worker(url, { type: "module" });
      worker.onmessage = ({ data }: MessageEvent<Reply | "ready" | null>) => {
        if (data === "ready") this.ready = true;
        else this.reply?.(data);
      };
      const unavailable = (event: Event) => {
        event.preventDefault();
        this.stopWorker();
      };
      worker.onerror = unavailable;
      worker.onmessageerror = unavailable;
    } catch { /* No worker support or denied by policy. Use the inline decoder. */ }
  }

  private stopWorker() {
    this.worker?.terminate();
    this.worker = undefined;
    this.ready = false;
    this.reply?.(null);
  }

  reset() {
    this.generation++;
    this.slowDraws = this.trial = this.baseline = this.trialCost = 0;
    this.delta.reset();
    this.queue.length = 0;
  }

  // Direct bitmap transfer is faster on most machines. Only keep an extra
  // offscreen pass when a short trial actually reduces decode + paint cost.
  observeDraw(drawMs: number, decodeMs: number, staged: boolean) {
    if (this.trial < 0 || typeof OffscreenCanvas !== "function") return;
    if (this.slowDraws < 4) {
      if (drawMs < 8) { this.slowDraws = this.baseline = 0; return; }
      this.slowDraws++;
      this.baseline += drawMs + decodeMs;
    } else if (!staged) this.trial = -1;
    else if (this.trial < 4) {
      this.trialCost += drawMs + decodeMs;
      if (++this.trial === 4 && this.trialCost >= this.baseline) this.trial = -1;
    }
  }

  close() {
    this.closed = true;
    this.reset();
    this.stopWorker();
  }

  submit(data: ArrayBuffer | Blob, sequence: number) {
    if (this.closed) return;
    // A key frame supersedes queued pictures. Never drop a reference in a
    // delta chain. At most two new pictures can arrive behind a retired job.
    const patch = data instanceof ArrayBuffer && isPatch(data);
    if (!patch) this.queue.length = 0;
    if (this.queue.length >= 2) { this.close(); this.failed(); return; }
    this.queue.push({ data, sequence, patch });
    if (!this.busy) void this.drain();
  }

  private restore(worker: Worker, request: Request) {
    return new Promise<Reply | null>(resolve => {
      this.reply = resolve;
      try {
        worker.postMessage(request, [request.packet, request.reference.bytes]);
      } catch {
        // A synchronous refusal leaves the original buffers usable locally.
        this.stopWorker();
      }
    });
  }

  private async drain() {
    this.busy = true;
    try {
      while (this.queue.length) {
        const { data, sequence, patch } = this.queue.shift()!;
        const version = this.generation;
        const reference = this.delta.reference;
        let result: Reply | null = null;
        // Key frames already use an async native decoder. Don't delay them
        // on worker startup, or pay an extra thread hop on Classic streams.
        if (patch && this.ready && this.worker && reference && data instanceof ArrayBuffer) {
          result = await this.restore(this.worker, { packet: data, reference, stage: this.slowDraws >= 4 && this.trial >= 0 });
          this.reply = undefined;
          if (version !== this.generation) {
            if (result && !(result.image instanceof Blob)) result.image.close();
            continue;
          }
          // Never try to reuse a detached reference after a worker crash.
          if (!result && (!data.byteLength || !reference.bytes.byteLength)) throw new Error("Cannot restore display frame");
        }
        let image: ImageBitmap | Blob, restoreMs: number, decodeMs = 0;
        if (result) {
          this.delta.reference = result.reference;
          ({ image, restoreMs, decodeMs } = result);
        } else {
          const start = performance.now();
          if (data instanceof Blob) this.delta.reset();
          image = data instanceof Blob ? data : this.delta.decode(data);
          restoreMs = performance.now() - start;
        }
        if (image instanceof Blob) {
          const start = performance.now();
          try { image = await createImageBitmap(image); }
          catch (error) {
            if (version !== this.generation) continue;
            throw error;
          }
          decodeMs = performance.now() - start;
        }
        try {
          if (version === this.generation) this.paint({ bitmap: image, sequence, restoreMs, decodeMs,
            worker: !!result, staged: !!result?.staged });
        } finally { image.close(); }
      }
    } catch {
      this.close();
      this.failed();
    } finally { this.busy = false; }
  }
}
