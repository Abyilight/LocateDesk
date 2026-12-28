// Keep the wire reference separate from the image currently being painted.
// Every ordered packet advances the reference even if the UI skips a draw.
const limit = 512 * 1024;

export type FrameReference = { bytes: ArrayBuffer; stamp: number | undefined };

export function isPatch(bytes: ArrayBuffer) {
  return bytes.byteLength >= 16 && new DataView(bytes).getUint32(0) === 0x4c444431; // LDD1
}

function stamp(bytes: Uint8Array) {
  let value = 2166136261;
  for (let i = 0; i < bytes.length; i++) value = Math.imul(value ^ bytes[i]!, 16777619);
  return value >>> 0;
}

export class FrameDelta {
  // A single owner at a time. The worker moves the compressed reference
  // (not the displayed bitmap) between threads without copying it.
  reference: FrameReference | undefined;

  reset() {
    this.reference = undefined;
  }

  decode(bytes: ArrayBuffer): Blob {
    const previous = this.reference;
    this.reset(); // Any malformed patch requires a fresh key frame.
    let image = new Uint8Array(bytes);
    let imageStamp: number | undefined;
    if (isPatch(bytes)) {
      const packet = new DataView(bytes);
      const source = previous && new Uint8Array(previous.bytes);
      const size = packet.getUint32(8, true);
      if (!source || size < 4096 || size > limit || bytes.byteLength >= size ||
          packet.getUint32(4, true) !== (previous.stamp ?? stamp(source))) throw new Error("Missing display reference");
      image = new Uint8Array(size);
      let dest = 0;
      for (let pos = 16; pos < bytes.byteLength;) {
        const run = packet.getInt32(pos, true), count = Math.abs(run);
        pos += 4;
        if (!run || count > size - dest) throw new Error("Invalid display run");
        if (run > 0) {
          image.set(new Uint8Array(bytes, pos, count), dest);
          pos += count;
        } else {
          const offset = packet.getUint32(pos, true);
          pos += 4;
          if (count < 16 || offset + count * 8 > source.length * 8) throw new Error("Invalid display offset");
          const start = offset >>> 3, shift = offset & 7;
          if (shift === 0) image.set(source.subarray(start, start + count), dest);
          else for (let i = 0; i < count; i++) {
            image[dest + i] = (source[start + i]! << shift) | (source[start + i + 1]! >>> (8 - shift));
          }
        }
        dest += count;
      }
      if (dest !== size || packet.getUint32(12, true) !== stamp(image)) throw new Error("Incomplete display frame");
      imageStamp = packet.getUint32(12, true);
    }
    if (image[0] !== 0xff || image[1] !== 0xd8 || image.at(-2) !== 0xff || image.at(-1) !== 0xd9)
      throw new Error("Expected a JPEG display frame");
    if (image.length >= 4096 && image.length <= limit)
      this.reference = { bytes: image.buffer, stamp: imageStamp };
    return new Blob([image], { type: "image/jpeg" });
  }
}
