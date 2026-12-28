import { FrameDelta, type FrameReference } from "./frame-delta";

export type Request = { packet: ArrayBuffer; reference: FrameReference; stage: boolean };
export type Reply = { image: ImageBitmap | Blob; reference: FrameReference; restoreMs: number; decodeMs: number; staged?: boolean };

// Dedicated worker; no access to the socket, controls or visible canvas.
// Transfer ownership of the next reference back with each result. No state
// survives a cancelled job, a resize or a switch to a different site.
let bitmapSupported = typeof createImageBitmap === "function";
let surface: OffscreenCanvas | undefined;
// On drivers where the first draw uploads the JPEG synchronously, try
// moving that work off the UI thread. Never transfer the visible canvas:
// it must still be cleared immediately on revocation and handle WebRTC.
function stage(bitmap: ImageBitmap) {
  try {
    if (!surface || surface.width !== bitmap.width || surface.height !== bitmap.height)
      surface = new OffscreenCanvas(bitmap.width, bitmap.height);
    const ctx = surface.getContext("2d", { alpha: false });
    if (!ctx || ctx.isContextLost?.()) return bitmap;
    ctx.drawImage(bitmap, 0, 0);
    const prepared = surface.transferToImageBitmap();
    bitmap.close();
    return prepared;
  } catch { return bitmap; }
}

self.onmessage = async ({ data }: MessageEvent<Request>) => {
  try {
    const start = performance.now();
    const delta = new FrameDelta();
    delta.reference = data.reference;
    const blob = delta.decode(data.packet);
    const reference = delta.reference!;
    const restoreMs = performance.now() - start;
    if (bitmapSupported) {
      let bitmap: ImageBitmap | undefined;
      try {
        const decoded = await createImageBitmap(blob);
        bitmap = data.stage ? stage(decoded) : decoded;
        if (bitmap === decoded) surface = undefined;
        const decodeMs = performance.now() - start - restoreMs;
        postMessage({ image: bitmap, reference, restoreMs, decodeMs, staged: bitmap !== decoded } satisfies Reply,
          { transfer: [bitmap, reference.bytes] });
        return;
      } catch {
        // Some engines expose bitmap creation but cannot transfer it. Keep
        // the costly restoration in the worker and use the native UI decoder.
        bitmap?.close();
        bitmapSupported = false;
      }
    }
    postMessage({ image: blob, reference, restoreMs, decodeMs: 0 } satisfies Reply,
      { transfer: [reference.bytes] });
  } catch { postMessage(null); } // Invalid reference or damaged packet.
};
postMessage("ready");
