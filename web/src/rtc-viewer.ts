// One-way media only. The grant-bound WebSocket remains the sole controller.
// Discard the whole peer on a resize, popup, change of host or revocation.
type Signal = { rtc: number; answer?: string; live: boolean; failed: boolean; encoder?: string };

export function receiveVideo(id: number, send: (type: string, data: object) => void,
    paint: (video: HTMLVideoElement) => void, status: (text: string) => void, fallback: () => void) {
  const peer = new RTCPeerConnection({ iceServers: [] });
  const element = document.createElement("video");
  element.autoplay = element.playsInline = element.muted = true;
  let closed = false, live = false, first = true, timer = 0, lastFrame = 0;
  function close() {
    if (closed) return;
    closed = true;
    clearTimeout(timer);
    peer.close();
    element.srcObject = null;
  }
  function fail() {
    if (closed) return;
    close();
    fallback();
  }
  function frame() {
    if (closed) return;
    if (live && element.videoWidth && element.videoHeight) {
      lastFrame = performance.now();
      clearTimeout(timer);
      timer = window.setTimeout(fail, 1500);
      paint(element);
      if (first) {
        first = false;
        status("WebRTC");
      }
    }
    element.requestVideoFrameCallback(frame);
  }
  peer.ontrack = ({ track, receiver }) => {
    if (closed) return;
    if ("jitterBufferTarget" in receiver) {
      try { receiver.jitterBufferTarget = 0; } catch { /* Use the browser default. */ }
    }
    track.onended = fail;
    element.srcObject = new MediaStream([track]);
    element.requestVideoFrameCallback(frame);
    void element.play().catch(fail);
  };
  peer.onconnectionstatechange = () => {
    if (closed) return;
    if (["disconnected", "failed", "closed"].includes(peer.connectionState)) fail();
  };
  async function open() {
    const video = peer.addTransceiver("video", { direction: "recvonly" });
    const codecs = RTCRtpReceiver.getCapabilities("video")?.codecs;
    if (codecs && video.setCodecPreferences) {
      const efficient = new Set<string>();
      const probe = async (contentType: string) => {
        if (!navigator.mediaCapabilities?.decodingInfo || !codecs.some(c => c.mimeType === contentType)) return;
        try {
          const result = await navigator.mediaCapabilities.decodingInfo({
            type: "webrtc", video: { contentType, width: innerWidth, height: innerHeight,
              bitrate: 8_000_000, framerate: 30 }
          });
          if (result.supported && result.smooth && result.powerEfficient) efficient.add(contentType);
        } catch { /* The hint is optional on older browsers. */ }
      };
      await Promise.race([Promise.all(["video/H264","video/VP8","video/VP9","video/AV1"].map(probe)),
        new Promise(r => setTimeout(r, 150))]);
      if (closed) return;
      const score = (mime: string) => Number(efficient.has(mime)) * 2 + Number(mime === "video/H264");
      video.setCodecPreferences([...codecs].sort((a,b) => score(b.mimeType) - score(a.mimeType)));
    }
    const offer = await peer.createOffer();
    if (closed) return;
    let offered = false;
    peer.onicecandidate = ({ candidate }) => {
      if (closed || offered || !candidate || candidate.type !== "host" ||
          candidate.protocol !== "udp" || !candidate.port) return;
      offered = true;
      // Only send the bound UDP port, never an address or a candidate string.
      send("rtc", { frame: id, value: offer.sdp, port: candidate.port });
    };
    await peer.setLocalDescription(offer);
  }
  timer = window.setTimeout(fail, 9000);
  void open().catch(fail);
  return {
    close,
    get live() { return live; },
    signal(message: Signal) {
      if (message.rtc !== id || closed) return;
      if (message.failed) return fail();
      if (message.answer) {
        void peer.setRemoteDescription({ type: "answer", sdp: message.answer }).catch(fail);
        return;
      }
      // Ticks are sent only when the upstream picture actually changes.
      // The final still is delivered reliably over the original WebSocket.
      if (message.live && !live) {
        lastFrame = performance.now();
        clearTimeout(timer);
        timer = window.setTimeout(fail, 1500);
      }
      live = message.live;
      if (live && performance.now() - lastFrame > 1300) return fail();
      if (live && message.encoder) status("WebRTC · " + message.encoder);
      if (!live) clearTimeout(timer);
    }
  };
}
