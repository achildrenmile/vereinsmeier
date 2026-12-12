import type { PowMessage, PowRequest } from './worker'

/** Solves a challenge in a Web Worker (a file of its own from the same origin, as the CSP demands). */
export function solveChallenge(request: PowRequest, onProgress: (tried: number) => void, signal: AbortSignal): Promise<number> {
  return new Promise((resolve, reject) => {
    const worker = new Worker(new URL('./worker.ts', import.meta.url), { type: 'module' })
    const abort = () => { worker.terminate(); reject(new DOMException('Aborted', 'AbortError')) }
    const finish = () => { worker.terminate(); signal.removeEventListener('abort', abort) }
    if (signal.aborted) return abort()
    signal.addEventListener('abort', abort)
    worker.onmessage = (e: MessageEvent<PowMessage>) => {
      if ('tried' in e.data) return onProgress(e.data.tried)
      finish()
      resolve(e.data.nonce)
    }
    worker.onerror = () => {
      finish()
      reject(new Error('Die Sicherheitsprüfung konnte in deinem Browser nicht ausgeführt werden. Bitte versuche es mit einem aktuellen Browser.'))
    }
    worker.postMessage(request)
  })
}
