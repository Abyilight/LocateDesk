import type { StreamPolicy } from "./stream-metrics";

// Each viewer origin has its own browser storage. Store neither a device ID
// nor site/session data. WebRTC is deliberately opt-in on every connection.
const choiceKey = "locatedesk-display-mode-v1", hintKey = "locatedesk-display-hint-v1";
const manual = new Set(["sharp", "saver", "ultra", "classic"]);
const day = 86_400_000;

export class DisplaySettings {
  mode = "auto";
  initialLevel = 0;
  private candidate = -1;
  private since = 0;
  private samples = 0;
  private readonly enabled: boolean;

  constructor(enabled: boolean) {
    this.enabled = enabled;
    if (!enabled) return;
    try {
      const choice = localStorage.getItem(choiceKey);
      if (choice && manual.has(choice)) this.mode = choice;
      if (this.mode !== "auto") return;
      const hint = JSON.parse(localStorage.getItem(hintKey) ?? "null");
      if (hint && [1, 2].includes(hint.level) && Number.isSafeInteger(hint.at) &&
          Date.now() >= hint.at && Date.now() - hint.at < day) this.initialLevel = hint.level;
    } catch { /* Restricted storage must never prevent opening a tab. */ }
  }

  select(mode: string) {
    this.mode = mode;
    this.candidate = -1;
    if (!this.enabled || mode === "video") return;
    this.initialLevel = 0;
    try {
      if (manual.has(mode)) localStorage.setItem(choiceKey, mode);
      else localStorage.removeItem(choiceKey);
      localStorage.removeItem(hintKey);
    } catch { /* Keep the choice in this tab only. */ }
  }

  // Remember sustained client pressure, not a slow handshake / transient Wi-Fi.
  // A hint is only a starting point; normal recovery applies immediately.
  observe(policy: StreamPolicy | undefined) {
    if (!this.enabled || this.mode !== "auto" || !policy || document.hidden) return;
    const level = policy.level === 0 ? 0 :
      policy.reason === "client" || policy.reason === "busy" ? Math.min(policy.level, 2) : -1;
    if (level === this.initialLevel || level < 0) { this.candidate = -1; return; }
    const now = performance.now();
    if (this.candidate !== level) {
      this.candidate = level;
      this.since = now;
      this.samples = 0;
    }
    if (++this.samples < 30 || now - this.since < 10_000) return;
    this.initialLevel = level;
    try {
      if (level) localStorage.setItem(hintKey, JSON.stringify({ level, at: Date.now() }));
      else localStorage.removeItem(hintKey);
    } catch { /* No retry loop on unavailable storage. */ }
  }
}
