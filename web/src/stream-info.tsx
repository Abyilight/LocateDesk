import { useEffect, useState } from "react";
import { X } from "lucide-react";
import { StreamMetrics } from "./stream-metrics";
export { StreamMetrics };
export type { StreamPolicy } from "./stream-metrics";

function policyLabel(reason: string) {
  switch (reason) {
    case "normal": return "Normal · 正常";
    case "handshake": return "Slow start · 連線較慢";
    case "saved": return "Saved · 上次設定";
    case "preference": return "Preference · 指定畫質";
    case "client": return "Decoding · 解碼負載";
    case "busy": return "Busy · 本機忙碌";
    case "delivery": return "Slow ACK · 回報較慢";
    case "recovering": return "Recovering · 恢復中";
    default: return "—";
  }
}

// Give a next step, not a definitive attribution: socket probes can include
// both browser and gateway scheduling, and an input ACK is not a site result.
function guidance(data: ReturnType<StreamMetrics["recent"]>, video: boolean) {
  if ((data.lag ?? 0) >= 100)
    return ["Browser pause", "本機瀏覽器曾暫停回應，可關閉不使用的分頁。"];
  if (!video && ((data.decode ?? 0) >= 32 || (data.restore ?? 0) >= 16))
    return ["Slow image processing", "畫面處理較慢，可縮小視窗或改用 Data saver。"];
  if ((data.dispatch ?? 0) >= 60)
    return ["Slow gateway input", "閘道處理操作較慢，請檢查伺服器負載。"];
  if ((data.jitter ?? 0) >= 30 || (data.rtt ?? 0) >= 100)
    return ["Slow or variable link", "連線延遲較高或不穩定，可用有線網路比較。"];
  if ((data.response ?? 0) >= 150)
    return ["Delayed input ACK", "操作回報較慢，請比較連線與閘道耗時。"];
  if (data.rtt === undefined)
    return ["Sampling", "正在觀察顯示狀況，靜止時不需要更新畫面。"];
  return ["No recent warning", "近期未發現明顯延遲，靜止時零幀屬正常。"];
}

type Props = { metrics: StreamMetrics; close: () => void; onReset?: () => void };
const ms = (n?: number) => n === undefined ? "—" : Math.round(n) + " ms";

// No periodic React updates while the panel is closed or the tab is hidden.
export function StreamInfo({ metrics, close, onReset }: Props) {
  const [{ rate, recent }, setSample] = useState(() => ({ rate: "Sampling…", recent: metrics.recent() }));
  useEffect(() => {
    let timer = 0;
    const visibility = () => {
      clearInterval(timer);
      if (document.hidden) return;
      let time = performance.now(), frames = metrics.frames, bytes = metrics.bytes;
      timer = window.setInterval(() => {
        const now = performance.now(), period = (now - time) / 1000;
        const fps = (metrics.frames - frames) / period;
        const mbps = (metrics.bytes - bytes) * 8 / period / 1e6;
        const rate = fps.toFixed(0) + " fps · " + (metrics.video ? "WebRTC" : mbps.toFixed(2) + " Mbps");
        setSample({ rate, recent: metrics.recent() });
        frames = metrics.frames;
        bytes = metrics.bytes;
        time = now;
      }, 1000);
    };
    visibility();
    document.addEventListener("visibilitychange", visibility);
    return () => {
      document.removeEventListener("visibilitychange", visibility);
      clearInterval(timer);
    };
  }, [metrics]);
  const { server, profile, video } = metrics;
  const [summary, tip] = guidance(recent, video);
  return <section className="stream-info" aria-label="Display statistics">
    <div className="stream-heading">
      <strong>Display statistics</strong>
      <button type="button" className="icon" aria-label="Close statistics" onClick={close}><X/></button>
    </div>
    <div className="stream-guidance" aria-live="polite" aria-atomic="true">
      <strong>{summary}</strong>
      <small lang="zh-Hant">{tip}</small>
    </div>
    <dl>
      <dt>Latest second</dt><dd>{rate}</dd>
      <dt>Picture</dt><dd>{metrics.width ? metrics.width + " × " + metrics.height : "—"}</dd>
      <dt>Processing</dt><dd>{video ? "WebRTC" : metrics.staged ? "Worker + Offscreen" : metrics.worker ? "Worker" : "Main thread"}</dd>
      {profile && <>
        <dt>Quality level</dt><dd>{profile.level ? "Saver " + profile.level : "Full"}</dd>
        <dt>Reason</dt><dd>{policyLabel(profile.reason)}</dd>
        {!video && profile.intervalMs !== undefined && <><dt>Target interval</dt><dd>{ms(profile.intervalMs)}</dd></>}
        {profile.visible !== undefined && <><dt>Visible views</dt><dd>{profile.visible}</dd></>}
        {!video && <><dt>Last picture ACK</dt><dd>{ms(profile.deliveryMs || undefined)}</dd></>}
      </>}
    </dl>
    <strong>Recent timings</strong>
    <dl>
      <dt>Socket RTT · P50</dt><dd>{ms(recent.rtt)}</dd>
      <dt>Jitter · P95</dt><dd>{ms(recent.jitter)}</dd>
      <dt>Input ACK · P95</dt><dd>{ms(recent.response)}</dd>
      <dt>Gateway dispatch · P95</dt><dd>{ms(recent.dispatch)}</dd>
      <dt>Extra wait · est. P95</dt><dd>{ms(recent.extra)}</dd>
      <dt>Main thread lag · peak</dt><dd>{ms(recent.lag)}</dd>
      <dt>Active frame gap · P95</dt><dd>{ms(recent.gap)}</dd>
      {!video && <>
        <dt>Frame restore · P95</dt><dd>{ms(recent.restore)}</dd>
        <dt>Decode & draw · P95</dt><dd>{ms(recent.decode)}</dd>
        <dt>Last JPEG decode & draw</dt><dd>{ms(metrics.decoded)}</dd>
        <dt>Delta frames</dt><dd>{metrics.patches}</dd>
      </>}
    </dl>
    <small>Up to 120 samples in 30 s. Frame gaps over 500 ms are excluded. Jitter compares consecutive RTTs.
      Input ACK measures dispatch, not website confirmation. Extra wait subtracts dispatch and the last RTT;
      it includes queuing and link variation.</small>
    <details>
      <summary>Connection & startup</summary>
      <dl>
        <dt>Socket connected</dt><dd>{ms(metrics.connected)}</dd>
        <dt>First picture</dt><dd>{ms(metrics.first)}</dd>
        {server && <>
          <dt>Server setup</dt><dd>{ms(server.prepare)}</dd>
          <dt>Navigation to commit</dt><dd>{ms(server.navigation)}</dd>
          <dt>Viewport & capture</dt><dd>{ms(server.capture)}</dd>
        </>}
      </dl>
      <small>First picture includes connection and server time, not website readiness. Still pages need no updates.</small>
    </details>
    {onReset && <button type="button" className="btn light" onClick={onReset}
      title="Forget saved display settings and return to Auto">Reset display settings</button>}
  </section>;
}
