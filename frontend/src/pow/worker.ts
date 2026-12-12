import { leadingZeroBits, prefixHasher } from './sha256'

export type PowRequest = { challenge: string; difficulty: number }
export type PowMessage = { tried: number } | { nonce: number }

const REPORT_EVERY = 1 << 14

/** Finds the nonce for ADR 0008: SHA-256(UTF-8(challenge + ":" + nonce)) starts with `difficulty` zero bits. */
self.onmessage = (e: MessageEvent<PowRequest>) => {
  const { challenge, difficulty } = e.data
  const encoder = new TextEncoder()
  const hash = prefixHasher(encoder.encode(challenge + ':'))
  for (let nonce = 0; ; nonce++) {
    if (leadingZeroBits(hash(encoder.encode(String(nonce)))) >= difficulty) {
      self.postMessage({ nonce } satisfies PowMessage)
      return
    }
    if (nonce % REPORT_EVERY === REPORT_EVERY - 1) self.postMessage({ tried: nonce + 1 } satisfies PowMessage)
  }
}
