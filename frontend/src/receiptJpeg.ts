import { isHeicHeader, renamed } from './receiptImage'

const LONG_EDGE = 4096

export class HeicNotReadable extends Error {
  constructor() {
    super('Dieses Foto ist im Format HEIC und lässt sich in diesem Browser nicht umwandeln. Bitte als JPEG aufnehmen (iPhone: Einstellungen > Kamera > Formate > Maximale Kompatibilität) oder mit Safari hochladen.')
  }
}

/** Returns the file unchanged unless it is a HEIC photo; that is drawn on a canvas and returned as JPEG. */
export async function jpegIfHeic(file: File): Promise<File> {
  const head = new Uint8Array(await file.slice(0, 12).arrayBuffer())
  if (!isHeicHeader(head)) return file
  try {
    const bmp = await createImageBitmap(file)
    const scale = Math.min(1, LONG_EDGE / Math.max(bmp.width, bmp.height))
    const canvas = document.createElement('canvas')
    canvas.width = Math.round(bmp.width * scale)
    canvas.height = Math.round(bmp.height * scale)
    const ctx = canvas.getContext('2d')
    if (!ctx) throw new Error('no canvas')
    ctx.fillStyle = '#fff'
    ctx.fillRect(0, 0, canvas.width, canvas.height)
    ctx.drawImage(bmp, 0, 0, canvas.width, canvas.height)
    bmp.close()
    const blob = await new Promise<Blob | null>(resolve => canvas.toBlob(resolve, 'image/jpeg', 0.92))
    if (!blob) throw new Error('no jpeg')
    return new File([blob], renamed(file.name, '.jpg'), { type: 'image/jpeg' })
  } catch {
    throw new HeicNotReadable()
  }
}
