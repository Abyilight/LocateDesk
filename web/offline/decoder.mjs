import assert from "node:assert/strict";

// Real worker, transfer lists and native JPEG decoder. Vary a JPEG comment
// between patches so using a stale reference cannot accidentally pass.
export async function checkDecoder(newPage) {
  const page = await newPage();
  try {
    await page.route("**/arbitrary/path", route => route.fulfill({
      contentType: "text/html", body: "<title>Offline worker</title>",
      headers: { "Content-Security-Policy": "default-src 'self'" }
    }));
    await page.goto("/arbitrary/path");
    const results = await page.evaluate(async () => {
      const { DisplayDecoder } = await import("/assets/decoder.js?v=offline");
      const canvas = document.createElement("canvas");
      canvas.width = canvas.height = 160;
      const context = canvas.getContext("2d");
      const pixels = context.createImageData(160, 160);
      for (let i = 0; i < pixels.data.length; i++) pixels.data[i] = i % 4 === 3 ? 255 : i * 53 % 251;
      context.putImageData(pixels, 0, 0);
      const jpeg = await new Promise(resolve => canvas.toBlob(resolve, "image/jpeg", .9));
      const base = new Uint8Array(await jpeg.arrayBuffer());
      if (base.length < 4096) throw new Error("Fixture too small for delta");
      function key(comment) {
        const bytes = new Uint8Array(base.length + 5);
        bytes.set([255, 216, 255, 254, 0, 3, comment]);
        bytes.set(base.subarray(2), 7);
        return bytes;
      }
      function hash(bytes) {
        let value = 2166136261;
        for (const b of bytes) value = Math.imul(value ^ b, 16777619);
        return value >>> 0;
      }
      function patch(from, to) {
        const image = key(to);
        const header = new DataView(new ArrayBuffer(35));
        header.setUint32(0, 0x4c444431);
        header.setUint32(4, hash(key(from)), true);
        header.setUint32(8, image.length, true);
        header.setUint32(12, hash(image), true);
        header.setInt32(16, 7, true);
        new Uint8Array(header.buffer).set(image.subarray(0, 7), 20);
        header.setInt32(27, 7 - image.length, true);
        header.setUint32(31, 7 * 8, true);
        return header.buffer;
      }
      const Native = Worker, runs = [];
      for (const mode of ["worker", "blocked", "transfer", "stage"]) {
        const frames = [];
        let initialized, finish;
        const ready = new Promise(resolve => initialized = resolve);
        const done = new Promise(resolve => finish = resolve);
        const timeout = new Promise((_, reject) =>
          setTimeout(() => reject(new Error("Offline decoder timed out: " + mode)), 5000));
        window.Worker = class extends Native {
          constructor(url, options) {
            if (mode === "blocked") { initialized(); throw new Error("Blocked"); }
            super(url, options);
            if (url.pathname === "/assets/display-worker.js" && url.search === "?v=offline")
              this.addEventListener("message", e => { if (e.data === "ready") setTimeout(initialized); });
          }
          postMessage(...args) {
            if (mode === "transfer") throw new DOMException("No transfer", "DataCloneError");
            super.postMessage(...args);
          }
        };
        const decoder = new DisplayDecoder(({ sequence, bitmap, worker, restoreMs, decodeMs, staged }) => {
          if (bitmap.width !== 160 || !(restoreMs >= 0 && decodeMs >= 0)) throw new Error("Bad result");
          if (mode === "stage" && sequence === 1)
            for (let n = 0; n < 4; n++) decoder.observeDraw(12, 2, false);
          if (staged !== (mode === "stage" && [2, 3].includes(sequence))) throw new Error("Incorrect staging");
          if (staged) {
            context.drawImage(bitmap, 0, 0);
            if (context.getImageData(0, 0, 160, 160).data.every((v, i) => i % 4 === 3 || v < 10))
              throw new Error("Blank offscreen picture");
          }
          frames.push([sequence, worker]);
          if (sequence === 3) {
            // Retire while the worker owns the reference. Neither its bitmap
            // nor its reference may reach the replacement view.
            queueMicrotask(() => {
              decoder.submit(patch(3, 4), 4);
              decoder.reset();
              decoder.submit(key(5).buffer, 5);
              decoder.submit(patch(5, 6), 6);
            });
          }
          if (sequence === 6) decoder.submit(patch(1, 7), 7); // stale reference must fail closed
        }, finish);
        decoder.submit(key(1).buffer, 1); // never needs worker readiness
        await Promise.race([ready, timeout]);
        decoder.submit(patch(1, 2), 2);
        decoder.submit(patch(2, 3), 3);
        await Promise.race([done, timeout]);
        decoder.close();
        runs.push(frames);
      }
      return runs;
    });
    for (const [index, actual] of results.entries()) {
      const worker = index === 0 || index === 3;
      assert.deepEqual(actual, [[1, false], [2, worker], [3, worker], [5, false], [6, worker]]);
    }
    console.log("PASS decoder: real worker, ordered patches, retired jobs, corrupt input and inline fallback.");
  } finally { await page.context().close(); }
}
