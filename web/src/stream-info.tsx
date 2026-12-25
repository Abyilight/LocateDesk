import { useEffect, useState } from "react";
import { X } from "lucide-react";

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

  draw(video: boolean) {
    if (!this.frames++) this.first = performance.now() - this.start;
    this.video = video;
  }
}

// Keep measurements local to this tab. No pixels, URLs, input or telemetry
// leave the viewer; no periodic rendering or polling while the panel is shut.
export function StreamInfo({ metrics, close }: { metrics: StreamMetrics; close: () => void }) {
  const [rate, setRate] = useState("Sampling…");
  useEffect(() => {
    let time = performance.now(), frames = metrics.frames, bytes = metrics.bytes;
    const timer = setInterval(() => {
      const now = performance.now(), period = (now - time) / 1000;
      const fps = (metrics.frames - frames) / period;
      const mbps = (metrics.bytes - bytes) * 8 / period / 1e6;
      setRate(fps.toFixed(0) + " fps · " + (metrics.video ? "WebRTC" : mbps.toFixed(2) + " Mbps"));
      frames = metrics.frames;
      bytes = metrics.bytes;
      time = now;
    }, 1000);
    return () => clearInterval(timer);
  }, [metrics]);
  const ms = (n: number) => Math.round(n) + " ms";
  const server = metrics.server;
  return <section className="stream-info" aria-label="Display statistics">
    <button className="icon" aria-label="Close statistics" onClick={close}><X/></button>
    <strong>Display statistics</strong>
    <dl>
      <dt>Latest second</dt><dd>{rate}</dd>
      <dt>Socket connected</dt><dd>{ms(metrics.connected)}</dd>
      <dt>First picture</dt><dd>{ms(metrics.first)}</dd>
      {server && <>
        <dt>Server setup</dt><dd>{ms(server.prepare)}</dd>
        <dt>Navigation to commit</dt><dd>{ms(server.navigation)}</dd>
        <dt>Viewport & capture</dt><dd>{ms(server.capture)}</dd>
      </>}
      {!metrics.video && <>
        <dt>Last JPEG decode & draw</dt><dd>{ms(metrics.decoded)}</dd>
        <dt>Delta frames</dt><dd>{metrics.patches}</dd>
      </>}
    </dl>
    <small>First picture includes connection and server time, not website readiness. Still pages need no updates.</small>
  </section>;
}
