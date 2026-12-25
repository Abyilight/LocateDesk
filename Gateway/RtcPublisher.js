// Runs only in a dedicated, blank publisher context. No page, cookies,
// scripts, audio, inputs or URLs from the remote website enter this process.
async ({ offer, width, height, address, port }) => {
  const peer = new RTCPeerConnection({ iceServers: [] });
  const canvas = document.createElement("canvas");
  canvas.width = width;
  canvas.height = height;
  const context = canvas.getContext("2d", { alpha: false });
  const stream = canvas.captureStream(0);
  const track = stream.getVideoTracks()[0];
  track.enabled = false;
  track.contentHint = "detail";
  const candidate = "a=candidate:1 1 udp 2113937151 " + address + " " + port + " typ host\r\n";
  await peer.setRemoteDescription({ type: "offer", sdp: offer.trimEnd() + "\r\n" + candidate });
  const sender = peer.addTrack(track, stream);
  const transceiver = peer.getTransceivers()[0];
  transceiver.direction = "sendonly";
  // Let the browser choose a platform encoder, not a raw capture of the
  // desktop. Hardware availability varies by driver and by session.
  const codecs = RTCRtpSender.getCapabilities("video")?.codecs;
  if (codecs && transceiver.setCodecPreferences) {
    // Check this viewport on this machine. A power-efficiency hint is not
    // proof that a hardware session was actually allocated at run time.
    const candidates = ["video/H264", "video/VP8", "video/VP9", "video/AV1"];
    const rank = new Map([["video/H264", 1]]);
    const probe = async contentType => {
      if (!codecs.some(c => c.mimeType === contentType) || !navigator.mediaCapabilities?.encodingInfo) return;
      try {
        const result = await navigator.mediaCapabilities.encodingInfo({
          type: "webrtc", video: { contentType, width, height, bitrate: 8_000_000, framerate: 30 }
        });
        if (result.supported && result.smooth && result.powerEfficient)
          rank.set(contentType, 10 - candidates.indexOf(contentType));
      } catch { /* No hint for this codec. */ }
    };
    await Promise.race([Promise.all(candidates.map(probe)), new Promise(r => setTimeout(r, 150))]);
    transceiver.setCodecPreferences([...codecs].sort((a,b) =>
      (rank.get(b.mimeType) || 0) - (rank.get(a.mimeType) || 0)));
  }
  const answer = await peer.createAnswer();
  let authorize, release;
  window.authorized = new Promise(resolve => { authorize = resolve; });
  window.disconnected = new Promise(resolve => { release = resolve; });
  const matches = () => {
    const remote = sender.transport?.iceTransport?.getSelectedCandidatePair?.()?.remote;
    return remote?.address === address && remote.port === port && remote.protocol === "udp";
  };
  const stop = () => {
    track.enabled = false;
    track.stop();
    authorize(false);
    release();
    peer.close();
  };
  peer.onconnectionstatechange = () => {
    if (peer.connectionState === "connected") {
      if (!matches()) return stop();
      sender.transport.iceTransport.onselectedcandidatepairchange = () => { if (!matches()) stop(); };
      authorize(true);
    } else if (["failed", "closed", "disconnected"].includes(peer.connectionState)) stop();
  };
  await peer.setLocalDescription(answer);
  const params = sender.getParameters();
  if (params.encodings.length) {
    params.encodings[0].maxBitrate = 8_000_000;
    params.encodings[0].maxFramerate = 30;
    params.degradationPreference = "maintain-resolution";
    await sender.setParameters(params).catch(() => {}); // Optional sender hints.
  }
  let frames = 0;
  window.publish = async jpeg => {
    if (peer.connectionState !== "connected" || !matches()) throw Error("Video stopped");
    const data = Uint8Array.fromBase64 ? Uint8Array.fromBase64(jpeg) :
      Uint8Array.from(atob(jpeg), c => c.charCodeAt(0));
    const bitmap = await createImageBitmap(new Blob([data], {type:"image/jpeg"}));
    try { context.drawImage(bitmap, 0, 0, width, height); }
    finally { bitmap.close(); }
    track.enabled = true;
    track.requestFrame();
    if (++frames !== 15) return null;
    const stats = await sender.getStats();
    for (const entry of stats.values()) {
      if (entry.type !== "outbound-rtp" || !entry.framesEncoded) continue;
      const codec = stats.get(entry.codecId)?.mimeType?.split("/")[1] || "video";
      return entry.powerEfficientEncoder === true ? codec + " · efficient" : codec;
    }
    return null;
  };
  // Signal only the initial answer, not any of the server's interface list.
  return answer.sdp;
}
