// Keep the wire reference separate from the image currently being painted.
// Every ordered packet advances the reference even if the UI skips a draw.
const limit = 512 * 1024;

function stamp(bytes: Uint8Array) {
  let value = 2166136261;
  for (let i = 0; i < bytes.length; i++) value = Math.imul(value ^ bytes[i]!, 16777619);
  return value >>> 0;
}

export class FrameDelta {
  private previous: Uint8Array<ArrayBuffer> | undefined;
  private previousStamp: number | undefined;

  reset() {
    this.previous = undefined;
    this.previousStamp = undefined;
  }

  decode(bytes: ArrayBuffer): Blob {
    const source = this.previous, sourceStamp = this.previousStamp;
    this.reset(); // Any malformed patch requires a fresh key frame.
    const packet = new DataView(bytes);
    let image = new Uint8Array(bytes);
    let imageStamp: number | undefined;
    if (bytes.byteLength >= 16 && packet.getUint32(0) === 0x4c444431) { // LDD1
      const size = packet.getUint32(8, true);
      if (!source || size < 4096 || size > limit || bytes.byteLength >= size ||
          packet.getUint32(4, true) !== (sourceStamp ?? stamp(source))) throw new Error("Missing display reference");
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
    if (image.length >= 4096 && image.length <= limit) {
      this.previous = image;
      this.previousStamp = imageStamp;
    }
    return new Blob([image], { type: "image/jpeg" });
  }
}
