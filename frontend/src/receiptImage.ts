/**
 * HEIC photos (iPhone default) are not read by the text recognition on the server (ADR 0004). The browser of the phone can
 * decode them itself, so a receipt photo is turned into a JPEG here before it is sent. Nothing leaves the device for that.
 */

const HEIC_BRANDS = ['heic', 'heix', 'hevc', 'hevx', 'heim', 'heis', 'mif1', 'msf1']

/** True if the first bytes are an ISO base media header with a HEIC/HEIF brand (the file name and type are not trusted). */
export function isHeicHeader(head: Uint8Array): boolean {
  if (head.length < 12) return false
  const text = (from: number) => String.fromCharCode(...head.slice(from, from + 4))
  return text(4) === 'ftyp' && HEIC_BRANDS.includes(text(8))
}

/** Same name with the extension of the new type. */
export function renamed(name: string, extension: string): string {
  const dot = name.lastIndexOf('.')
  return (dot > 0 ? name.slice(0, dot) : name || 'beleg') + extension
}
