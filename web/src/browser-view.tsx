import { useEffect, useRef, useState } from "react";
import { Activity, ArrowLeft, ArrowRight, Keyboard, LoaderCircle, LockKeyhole, RotateCw, SlidersHorizontal, Users, X } from "lucide-react";
import type { BrowserSettings, Site } from "./shared";
import { BrowserOptions } from "./browser-options";
import { FrameDelta } from "./frame-delta";
import { receiveVideo } from "./rtc-viewer";
import { StreamInfo, StreamMetrics } from "./stream-info";

type Preview = { site: Site; close: (shared: boolean) => void };
type Props = { preview: Preview; host?: never; portal?: never; name?: never } |
  { preview?: never; host: string; portal: string; name: string };
type Position = { x: number; y: number };
function constrained() {
  // The browser's internet estimate can be slow even on loopback or a
  // gigabit LAN. Honor explicit data saving; measure the actual viewer link.
  return (navigator as Navigator & { connection?: { saveData?: boolean } }).connection?.saveData === true;
}
const keys = new Set(["Enter", "Backspace", "Tab", "Delete", "ArrowLeft", "ArrowRight", "ArrowUp",
  "ArrowDown", "Home", "End", "Escape", "PageUp", "PageDown", " "]);

// No upstream DOM or remote scripts are installed on the gateway origin.
export function BrowserView({ preview, host, portal, name }: Props) {
  const dialog = useRef<HTMLDialogElement>(null);
  const canvas = useRef<HTMLCanvasElement>(null);
  const input = useRef<HTMLTextAreaElement>(null);
  const socket = useRef<WebSocket | null>(null);
  const view = useRef(0);
  const previewCommand = useRef<(action: "check" | "share", options: BrowserSettings) => void>(undefined);
  const [ready, setReady] = useState(false);
  const [publishing, setPublishing] = useState(false);
  const [currentHost, setCurrentHost] = useState("");
  const [popup, setPopup] = useState(false);
  const [options, setOptions] = useState(false);
  const [outside, setOutside] = useState("");
  const [settings, setSettings] = useState<BrowserSettings>(preview?.site.settings ?? { tabMode: false, domains: [] });
  const [checking, setChecking] = useState(false);
  const [error, setError] = useState("");
  const [attempt, setAttempt] = useState(0);
  const [stream, setStream] = useState("pending");
  const [quality, setQuality] = useState("auto");
  const changeQuality = useRef<(value: string) => void>(undefined);
  const [fast, setFast] = useState(false);
  const [canVideo, setCanVideo] = useState(false);
  const [videoStatus, setVideoStatus] = useState("");
  const metrics = useRef<StreamMetrics | null>(null);
  const [info, setInfo] = useState(false);
  const id = preview?.site.id;
  const sharingVersion = preview?.site.sharingVersion;
  const configured = preview ? new URL(preview.site.url).hostname : host;
  const away = !!preview && !!currentHost && currentHost !== configured && !settings.domains?.includes(currentHost);
  const blocked = !ready || publishing || away || popup || !currentHost;
  const done = useRef(preview?.close);
  done.current = preview?.close;

  function send(type: string, data = {}) {
    if (socket.current?.readyState === WebSocket.OPEN)
      socket.current.send(JSON.stringify({ type, view: view.current, ...data }));
  }

  function check(next: BrowserSettings) {
    previewCommand.current?.("check", next);
  }

  useEffect(() => { dialog.current?.showModal(); }, []);
  useEffect(() => {
    const screen = canvas.current!;
    const keyboard = input.current!;
    const display = screen.getContext("2d", { alpha: false })!;
    let open = true, shown = false, drawing = false, generation = 0;
    let layout = 0, incomingView = 0, acknowledged = 0, transitioning = false;
    let pointer: number | undefined, composition: number | undefined;
    let pending: { image: Blob; sequence: number } | undefined, mouse: Position | undefined, touch: Position | undefined;
    let wheel: (Position & { dx: number; dy: number }) | undefined;
    let adaptive = false, received = 0, resizing = 0;
    let moving = false, frame = 0, deadline = 0;
    view.current = 0;
    setOutside("");
    setStream("pending"); setQuality("auto");
    setReady(false); setError(""); setPublishing(false); setCurrentHost(""); setChecking(false); setPopup(false);
    const path = id ? "/api/admin/sites/" + id + "/preview" : "/.locatedesk/view";
    const stats = metrics.current = new StreamMetrics();
    setInfo(false);
    const ws = new WebSocket((location.protocol === "https:" ? "wss://" : "ws://") + location.host + path);
    ws.binaryType = "arraybuffer";
    const delta = new FrameDelta();
    let video: ReturnType<typeof receiveVideo> | undefined, offer = 0;
    setFast(false); setCanVideo(false); setVideoStatus("");
    function leaveVideo(reason = "") {
      if (!video) return;
      video.close();
      video = undefined;
      setVideoStatus(reason);
      setQuality("ultra");
      if (open) send("quality", { value: "ultra" });
    }
    changeQuality.current = value => {
      if (!open) return;
      video?.close(); video = undefined;
      setVideoStatus("");
      setQuality(value);
      send("quality", { value, constrained: constrained() });
      if (value !== "video") return;
      setVideoStatus("Connecting video…");
      const fallback = () => leaveVideo("Video unavailable · Using Ultra");
      try {
        video = receiveVideo(++offer, send, element => {
          if (!open || !shown || !incomingView || view.current !== incomingView || !video?.live) return;
          display.drawImage(element, 0, 0, screen.width, screen.height);
          stats.draw(true);
        }, setVideoStatus, fallback);
      } catch {
        setQuality("ultra"); setVideoStatus("Video unavailable · Using Ultra");
        send("quality", { value: "ultra" });
      }
    };
    socket.current = ws;
    const waitForFrame = () => {
      clearTimeout(deadline);
      deadline = window.setTimeout(() => {
        if (!open || shown) return;
        clear(); ws.close(); setOptions(false); setPublishing(false); setPopup(false);
        setError("No picture arrived from the server browser. Check the website connection and try again.");
      }, 45000);
    };
    function acknowledge(sequence: number) {
      if (adaptive && sequence > acknowledged) {
        acknowledged = sequence;
        send("painted", { frame: sequence });
      }
    }
    function retire() {
      leaveVideo();
      delta.reset();
      // Invalidate both the visible target and any in-progress bitmap decode.
      // Release the slow viewer's delivery slot even when discarding a frame.
      generation++; pending = undefined; shown = false; setReady(false);
      view.current = incomingView = 0;
      mouse = touch = wheel = undefined; pointer = undefined;
      keyboard.value = "";
      // Do not dismiss a mobile keyboard during a resize unless we must
      // cancel an unfinished composition.
      if (composition !== undefined) keyboard.blur();
      acknowledge(received);
      if (!adaptive || !document.hidden) waitForFrame();
      display.clearRect(0, 0, screen.width, screen.height);
    }
    previewCommand.current = (action, next) => {
      if (!open || !shown || transitioning) return;
      send(action, { settings: next });
      transitioning = true;
      if (action === "share") setPublishing(true);
      else setSettings(next);
      retire();
    };
    waitForFrame();
    const size = () => {
      const scale = Math.max(1, screen.clientWidth / 1920, screen.clientHeight / 1200);
      return { width: Math.max(320, Math.round(screen.clientWidth / scale)),
        height: Math.max(200, Math.round(screen.clientHeight / scale)) };
    };
    let viewport = size();
    ws.onopen = () => {
      stats.connected = performance.now() - stats.start;
      viewport = size();
      if (open) send("open", { ...viewport, adaptive: true, delta: true, constrained: constrained(), sharingVersion,
        value: id ? undefined : location.pathname + location.search + location.hash });
    };
    const resize = new ResizeObserver(() => {
      if (resizing) return;
      resizing = requestAnimationFrame(() => {
        resizing = 0;
        const next = size();
        if (!open || ws.readyState !== WebSocket.OPEN ||
            next.width === viewport.width && next.height === viewport.height) return;
        viewport = next;
        retire();
        send("resize", { ...viewport, layout: ++layout });
      });
    });
    resize.observe(screen);
    const visibility = () => {
      if (!open || !adaptive) return;
      if (document.hidden) { leaveVideo(); clearTimeout(deadline); }
      else if (!shown) waitForFrame();
      send("visibility", { value: document.hidden ? "hidden" : "visible" });
    };
    document.addEventListener("visibilitychange", visibility);

    async function draw() {
      if (drawing) return;
      drawing = true;
      try {
        while (pending && open) {
          const { image, sequence } = pending, version = generation; pending = undefined;
          const started = performance.now();
          const bitmap = await createImageBitmap(image);
          if (open && version === generation && incomingView && !video?.live && sequence > acknowledged) {
            if (screen.width !== bitmap.width) screen.width = bitmap.width;
            if (screen.height !== bitmap.height) screen.height = bitmap.height;
            display.drawImage(bitmap, 0, 0);
            stats.draw(false);
            stats.decoded = performance.now() - started;
            // Cumulative delivery acknowledgements include skipped old frames.
            view.current = incomingView;
            acknowledge(sequence);
            if (!shown) {
              shown = true; clearTimeout(deadline); setReady(true);
              if (matchMedia("(pointer: fine)").matches) keyboard.focus({ preventScroll: true });
            }
          }
          bitmap.close();
        }
      } catch { ws.close(); }
      finally { drawing = false; }
    }
    ws.onmessage = e => {
      if (!open) return;
      if (e.data === "shared" && id) { open = false; done.current?.(true); }
      else if (e.data instanceof ArrayBuffer || e.data instanceof Blob) {
        const sequence = ++received;
        stats.bytes += e.data instanceof Blob ? e.data.size : e.data.byteLength;
        if (e.data instanceof ArrayBuffer && e.data.byteLength >= 16 && new DataView(e.data).getUint32(0) === 0x4c444431)
          stats.patches++;
        if (!incomingView || transitioning) { acknowledge(sequence); return; }
        // Advance the reference even when the pending picture will be skipped.
        try {
          const image = e.data instanceof Blob ? e.data : delta.decode(e.data);
          pending = { image, sequence }; void draw();
        } catch { ws.close(); }
      }
      else {
        const status = e.data === "checking" ? null : JSON.parse(e.data);
        if (status?.rtc) {
          video?.signal(status);
          if (video?.live) { pending = undefined; acknowledge(received); }
          return;
        }
        if (status?.stream) {
          adaptive = true; setStream(status.stream);
          if (status.startup) stats.server = status.startup;
          setFast(!!status.delta);
          setCanVideo(!id && !!status.video && typeof RTCPeerConnection === "function" &&
            "requestVideoFrameCallback" in HTMLVideoElement.prototype);
          if (document.hidden) visibility();
          return;
        }
        if (status?.blocked) { if (incomingView) setOutside(status.blocked); return; }
        if (status && (transitioning || (status.layout ?? 0) !== layout)) return;
        if (status && !adaptive) setStream(""); // Older servers send only host information.
        setOutside("");
        // A fresh tab or a different sign-in host replaces the entire view.
        // Do not put an old frame under the new host label.
        retire();
        if (!status) { transitioning = false; setChecking(true); setCurrentHost(""); setPopup(false); }
        else {
          incomingView = status.view;
          setCurrentHost(status.host); setPopup(status.popup);
        }
      }
    };
    function clear() {
      open = false; view.current = 0; pending = undefined; clearTimeout(deadline);
      video?.close(); video = undefined; delta.reset();
      display.clearRect(0, 0, screen.width, screen.height);
      keyboard.value = "";
    }
    ws.onclose = e => {
      if (!open) return;
      clear(); setReady(false); setPublishing(false); setOptions(false); setPopup(false);
      setError(e.reason || (id ? "Preview ended. Close it and reopen the website to load the latest settings." : shown ? adaptive ?
        "This session ended. Reconnect opens a new tab. Check any pending action before submitting it again." :
        "This session ended. Check your access or reopen the shortcut." :
        "Cannot connect to the server browser. Check access or close an unused shared tab."));
    };
    const point = (event: MouseEvent) => {
      const box = screen.getBoundingClientRect();
      const { width, height } = viewport;
      return {
        x: Math.round((event.clientX - box.left) * width / box.width),
        y: Math.round((event.clientY - box.top) * height / box.height)
      };
    };
    function flushMovement() {
      if (wheel) { send("scroll", wheel); wheel = undefined; }
      if (mouse && ws.bufferedAmount < 8192) send("move", mouse);
      mouse = undefined;
    }
    function queueMovement() {
      if (frame) return;
      // Send the leading event immediately. Coalesce a burst into at most
      // one update per repaint, without delaying a single scroll or hover.
      flushMovement();
      frame = requestAnimationFrame(function next() {
        if (!wheel && !mouse) { frame = 0; return; }
        flushMovement();
        frame = requestAnimationFrame(next);
      });
    }
    function scroll(pos: Position, dx: number, dy: number) {
      wheel = { ...pos, dx: (wheel?.dx ?? 0) + dx, dy: (wheel?.dy ?? 0) + dy };
      queueMovement();
    }
    screen.onpointerdown = e => {
      if (e.button || !shown || pointer !== undefined) return;
      e.preventDefault();
      pointer = e.pointerId;
      mouse = undefined; flushMovement();
      screen.setPointerCapture(e.pointerId);
      if (e.pointerType === "touch") { touch = point(e); moving = false; return; }
      keyboard.focus({ preventScroll: true });
      send("down", point(e));
    };
    screen.onpointermove = e => {
      if (!shown || (pointer !== undefined && pointer !== e.pointerId)) return;
      const pos = point(e);
      if (touch) {
        const dx = touch.x - pos.x, dy = touch.y - pos.y;
        if (Math.abs(dx) + Math.abs(dy) > 5 || moving) {
          scroll(touch, dx, dy); moving = true; touch = pos;
        }
        return;
      }
      mouse = pos;
      queueMovement();
    };
    screen.onpointercancel = screen.onpointerup = e => {
      if (!shown || e.button > 0 || pointer !== e.pointerId) return;
      pointer = undefined;
      mouse = undefined; flushMovement();
      if (touch) {
        if (!moving && e.type === "pointerup") { send("down", touch); send("up", touch); }
        touch = undefined;
      } else if (e.type === "pointercancel") send("cancel");
      else send("up", point(e));
    };
    screen.onwheel = e => {
      e.preventDefault();
      if (!shown) return;
      const factor = e.deltaMode === 1 ? 16 : e.deltaMode === 2 ? viewport.height : 1;
      scroll(point(e), Math.round(e.deltaX * factor), Math.round(e.deltaY * factor));
    };
    keyboard.onkeydown = e => {
      if (!shown || !open) { e.preventDefault(); return; }
      if (e.isComposing || e.altKey) return;
      let value = e.key;
      if (e.ctrlKey || e.metaKey) {
        if (!["a", "z", "y"].includes(value.toLowerCase())) return;
        value = "Control+" + value.toLowerCase();
      } else if (!keys.has(value)) return;
      else if (value === " ") value = "Space";
      else if (value === "Tab" && e.shiftKey) value = "Shift+Tab";
      e.preventDefault(); send("key", { value });
    };
    const text = (accept: boolean) => {
      const value = keyboard.value;
      keyboard.value = "";
      if (accept && open && shown && value && value.length <= 4096) send("text", { value });
    };
    const beginComposition = () => { composition = shown ? generation : -1; };
    const endComposition = () => {
      text(composition === generation);
      composition = undefined;
    };
    keyboard.oninput = e => {
      const event = e as InputEvent;
      if (!event.isComposing && composition === undefined)
        text(event.inputType !== "insertFromComposition" && event.inputType !== "insertCompositionText");
    };
    keyboard.addEventListener("compositionstart", beginComposition);
    keyboard.addEventListener("compositionend", endComposition);
    const hide = () => { clear(); ws.close(); };
    const restore = (e: PageTransitionEvent) => { if (e.persisted) setAttempt(n => n + 1); };
    window.addEventListener("pagehide", hide);
    window.addEventListener("pageshow", restore);
    return () => {
      previewCommand.current = undefined;
      keyboard.removeEventListener("compositionstart", beginComposition);
      keyboard.removeEventListener("compositionend", endComposition);
      window.removeEventListener("pagehide", hide);
      window.removeEventListener("pageshow", restore);
      document.removeEventListener("visibilitychange", visibility);
      cancelAnimationFrame(frame); cancelAnimationFrame(resizing); resize.disconnect(); hide(); socket.current = null;
    };
  }, [id, attempt, sharingVersion]);

  const viewer = <div className="browser-view">
    <div className="browser-toolbar">
      <nav aria-label="Website navigation">
        <button className="icon" disabled={!ready} aria-label="Go back" onClick={() => send("back")}><ArrowLeft/></button>
        <button className="icon" disabled={!ready} aria-label="Go forward" onClick={() => send("forward")}><ArrowRight/></button>
        <button className="icon" disabled={!ready} aria-label="Reload website" onClick={() => send("reload")}><RotateCw/></button>
      </nav>
      <div className={"browser-origin" + (away ? " external" : "")}>
        <LockKeyhole/><strong title={currentHost || configured}>{currentHost || configured}</strong>
        {videoStatus && <span className="video-status" role="status" title={videoStatus}>{videoStatus}</span>}
        {!preview && <button type="button" className="icon" aria-label="Display statistics" title="Display statistics"
          aria-expanded={info} onClick={() => setInfo(!info)}><Activity/></button>}
      </div>
      {popup && <button className="btn light" disabled={!ready} onClick={() => send("close-popup")}><X/>Close popup</button>}
      {stream && <select className="stream-quality" aria-label="Stream quality" value={quality} disabled={stream === "pending"}
        title="Ultra prioritizes live updates. Video uses WebRTC for motion. Classic sends whole pictures. Sharp favors detail."
        onChange={e => {
          changeQuality.current?.(e.target.value);
          if (matchMedia("(pointer: fine)").matches) input.current?.focus({ preventScroll: true });
        }}>
        <option value="auto">{stream === "saver" ? "Auto · Saver" : "Auto"}</option>
        {fast && <option value="ultra">{stream === "saver" ? "Ultra · Saver" : "Ultra"}</option>}
        {canVideo && <option value="video" disabled={!ready}>Video</option>}
        <option value="sharp">Sharp</option>
        <option value="saver">Data saver</option>
        {fast && <option value="classic">Classic</option>}
      </select>}
      <button className="icon" aria-label="Show keyboard" title="Show keyboard" disabled={!ready}
        onClick={() => input.current?.focus({ preventScroll: true })}><Keyboard/></button>
      {preview ? <>
        <button className="btn light site-settings" aria-label="Site options" title="Site options" disabled={!ready || publishing || popup}
          onClick={() => setOptions(true)}><SlidersHorizontal/><span>Site options</span></button>
        <button className="btn light" onClick={() => preview.close(false)} disabled={publishing}>Cancel</button>
        <button className="btn light" title="Close this tab and reopen the saved URL in a fresh private tab. No access is granted."
          disabled={blocked} onClick={() => check(settings)}>Check sign-in</button>
        <button className="btn light primary" disabled={blocked} onClick={() => previewCommand.current?.("share", settings)}>
          <Users/>{preview.site.browserStatus === "active" ? "Replace sign-in" : "Enable shared access"}
        </button>
      </> : <a href={portal} className="btn light">Back to LocateDesk</a>}
    </div>
    {preview ? <p className={"browser-note" + (away ? " external" : "")} id="share-title">
      <strong>{preview.site.name}</strong>
      <span>{popup ? "Private popup · Verify the domain above. Finish signing in or close the popup to return." :
        away ? <>Verify the sign-in domain. Return to {configured} before sharing. If this is the app itself,{" "}
          <button type="button" className="link" onClick={() => setOptions(true)}>review app domains</button>.</> :
        checking ? <>Private check · {settings.tabMode ? "Tab mode is on. Only share if this tab is signed in." :
          <>If this tab is signed out, <button type="button" className="link" disabled={blocked}
            onClick={() => check({ ...settings, tabMode: true })}>Try tab mode</button></>}</> :
        "Private setup · Sign in first, then optionally check in a fresh tab. Approved devices will have this account’s permissions."}</span>
    </p> : <p className="browser-note"><Users/><strong>{name}</strong>{popup ? "Popup · Close it to return to this tab." :
      "Shared access · Signing out affects everyone using this shortcut."}</p>}
    <div className="browser-stage">
      <canvas ref={canvas} aria-label="Server browser"/>
      <textarea ref={input} aria-label="Website keyboard" autoComplete="off" autoCapitalize="off" autoCorrect="off" spellCheck={false}/>
      {info && ready && metrics.current && <StreamInfo metrics={metrics.current} close={() => setInfo(false)}/>}
      {ready && outside && <div className="outside-notice" role="status">
        <span><strong>{outside}</strong> is outside this shared app. The link was not opened.</span>
        <button className="icon" aria-label="Dismiss notice" onClick={() => setOutside("")}><X/></button>
      </div>}
      {!ready && <div role={error ? "alert" : "status"} className="browser-message">
        {error ? <>{error}{preview ?
          <button className="btn" onClick={() => preview.close(false)}>Close preview</button> :
          <button className="btn" onClick={() => setAttempt(n => n + 1)}>Reconnect</button>}</> :
          <><LoaderCircle className="spin"/>Opening the website on the server…</>}
      </div>}
    </div>
    {options && preview && <BrowserOptions configured={configured} current={currentHost} settings={settings}
      close={() => setOptions(false)} apply={next => {
        setOptions(false);
        if (checking && !popup && ready && (currentHost === configured || next.domains?.includes(currentHost))) check(next);
        else setSettings(next);
      }}/>}
  </div>;
  return preview ? <dialog className="browser-dialog" ref={dialog} aria-labelledby="share-title"
    onCancel={e => { e.preventDefault(); if (!publishing) preview.close(false); }}>{viewer}</dialog> : viewer;
}
