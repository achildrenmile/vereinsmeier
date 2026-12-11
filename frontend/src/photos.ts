import { useEffect, useState } from 'react'
import { api } from './api'
import { userManager } from './auth'

/** Loads a protected image (needs the bearer token) as an object URL; null while loading or if missing. */
export function useProtectedImage(url: string | null): string | null {
  const [src, setSrc] = useState<string | null>(null)
  useEffect(() => {
    setSrc(null)
    if (!url) return
    let objectUrl: string | null = null
    let alive = true
    userManager().getUser()
      .then(u => fetch(url, { headers: u ? { Authorization: `Bearer ${u.access_token}` } : {} }))
      .then(res => (res.ok ? res.blob() : null))
      .then(b => { if (b && alive) { objectUrl = URL.createObjectURL(b); setSrc(objectUrl) } })
      .catch(() => undefined)
    return () => { alive = false; if (objectUrl) URL.revokeObjectURL(objectUrl) }
  }, [url])
  return src
}

/**
 * Small JPEG preview (max. 320 px) drawn in the browser. Returns null if the browser cannot decode
 * the file (e.g. HEIC outside Safari); the server then stores the photo without preview.
 */
export async function makeThumbnail(file: File, size = 320): Promise<Blob | null> {
  try {
    const bmp = await createImageBitmap(file)
    const scale = Math.min(1, size / Math.max(bmp.width, bmp.height))
    const canvas = document.createElement('canvas')
    canvas.width = Math.round(bmp.width * scale)
    canvas.height = Math.round(bmp.height * scale)
    canvas.getContext('2d')?.drawImage(bmp, 0, 0, canvas.width, canvas.height)
    bmp.close()
    return await new Promise(resolve => canvas.toBlob(resolve, 'image/jpeg', 0.8))
  } catch {
    return null
  }
}

/** Uploads a photo with its preview (multipart PUT). */
export async function uploadPhoto(url: string, file: File): Promise<void> {
  const fd = new FormData()
  fd.append('file', file)
  const thumb = await makeThumbnail(file)
  if (thumb) fd.append('thumbnail', thumb, 'thumbnail.jpg')
  await api.put(url, fd)
}

export const deletePhoto = (url: string) => api.del(url)
