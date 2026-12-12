/**
 * Synchronous SHA-256 (FIPS 180-4) for the proof of work: crypto.subtle is asynchronous, which is far too slow for
 * tens of thousands of short messages. Not for anything that needs constant time.
 */
const K = new Uint32Array([
  0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
  0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
  0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
  0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
  0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
  0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
  0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
  0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
])
const INITIAL = [0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19]
const W = new Uint32Array(64)

/** Adds one 64-byte block at `offset` to the state. */
function compress(state: Uint32Array, data: Uint8Array, offset: number) {
  for (let i = 0; i < 16; i++, offset += 4)
    W[i] = (data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3]
  for (let i = 16; i < 64; i++) {
    const x = W[i - 15], y = W[i - 2]
    const s0 = ((x >>> 7) | (x << 25)) ^ ((x >>> 18) | (x << 14)) ^ (x >>> 3)
    const s1 = ((y >>> 17) | (y << 15)) ^ ((y >>> 19) | (y << 13)) ^ (y >>> 10)
    W[i] = W[i - 16] + s0 + W[i - 7] + s1
  }
  let a = state[0], b = state[1], c = state[2], d = state[3], e = state[4], f = state[5], g = state[6], h = state[7]
  for (let i = 0; i < 64; i++) {
    const s1 = ((e >>> 6) | (e << 26)) ^ ((e >>> 11) | (e << 21)) ^ ((e >>> 25) | (e << 7))
    const t1 = (h + s1 + ((e & f) ^ (~e & g)) + K[i] + W[i]) | 0
    const s0 = ((a >>> 2) | (a << 30)) ^ ((a >>> 13) | (a << 19)) ^ ((a >>> 22) | (a << 10))
    const t2 = (s0 + ((a & b) ^ (a & c) ^ (b & c))) | 0
    h = g; g = f; f = e; e = (d + t1) | 0
    d = c; c = b; b = a; a = (t1 + t2) | 0
  }
  state[0] += a; state[1] += b; state[2] += c; state[3] += d
  state[4] += e; state[5] += f; state[6] += g; state[7] += h
}

/** Returns a function that hashes `prefix + suffix`; the full blocks of the prefix are processed only once. */
export function prefixHasher(prefix: Uint8Array) {
  const head = Uint32Array.from(INITIAL)
  const done = prefix.length - (prefix.length % 64)
  for (let i = 0; i < done; i += 64) compress(head, prefix, i)
  const rest = prefix.subarray(done)
  const state = new Uint32Array(8)

  return (suffix: Uint8Array): Uint32Array => {
    const length = rest.length + suffix.length
    const tail = new Uint8Array(Math.ceil((length + 9) / 64) * 64)
    tail.set(rest)
    tail.set(suffix, rest.length)
    tail[length] = 0x80
    const view = new DataView(tail.buffer)
    const bytes = done + length
    view.setUint32(tail.length - 8, Math.floor(bytes / 0x20000000))
    view.setUint32(tail.length - 4, bytes << 3)
    state.set(head)
    for (let i = 0; i < tail.length; i += 64) compress(state, tail, i)
    return state
  }
}

export function leadingZeroBits(hash: Uint32Array) {
  let bits = 0
  for (const word of hash) {
    const zeros = Math.clz32(word)
    bits += zeros
    if (zeros < 32) break
  }
  return bits
}
