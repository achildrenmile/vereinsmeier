import { ApiError, publicRequest } from '../api'
import { solveChallenge } from '../pow'

/** A challenge is valid for 30 minutes (ADR 0008); a solution older than this is replaced instead of sent. */
const MAX_AGE_MS = 28 * 60_000
const ATTEMPTS = 3

/**
 * Sends the application with a solved challenge. Every attempt uses a new challenge, because one counts only once.
 * Date.now() keeps running while a device sleeps, which is the usual reason for an expired challenge.
 */
export async function submitApplication(body: object, onProgress: (tried: number) => void, signal: AbortSignal) {
  for (let attempt = 1; ; attempt++) {
    const started = Date.now()
    const expired = () => Date.now() - started > MAX_AGE_MS
    const { challenge, difficulty } = await publicRequest<{ challenge: string; difficulty: number }>('GET', '/api/applications/challenge')
    const nonce = await solveChallenge({ challenge, difficulty }, onProgress, signal)
    if (expired() && attempt < ATTEMPTS) continue
    try {
      await publicRequest('POST', '/api/applications', { ...body, challenge, nonce })
      return
    } catch (e) {
      if (!(e instanceof ApiError && e.status === 422 && expired() && attempt < ATTEMPTS)) throw e
    }
  }
}
