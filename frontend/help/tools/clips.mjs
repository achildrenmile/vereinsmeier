// Scripts and hashes of the help clips (UC-H-02, ADR 0018). No browser here: used by render-clips.mjs and by the tests.
import { createHash } from 'node:crypto'
import { existsSync, readdirSync, readFileSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { assetsOf, canonical, ENCODING, RENDERER_VERSION, validateScript } from '../../src/help/clip.ts'

export const frontendDir = join(dirname(fileURLToPath(import.meta.url)), '..', '..')
export const videosDir = join(frontendDir, 'help', 'videos')
/** What every clip starts from (the empty database and the invented members); part of the hash of every clip. A clip names its own data in `seed`. */
export const SEED_FILES = ['help/tools/seed.sql', 'help/videos/reset.sql']
export const seedPaths = script => (script.seed ?? []).map(f => `help/videos/seed/${f}`)

export const sha256 = data => createHash('sha256').update(data).digest('hex')

/**
 * The hash that decides whether a clip is rendered again: script (the order of keys does not matter), version of the renderer,
 * encoder settings and the content of every input (uploaded files, source files of the pages the clip shows, seed data).
 * `inputs`: name → content (string or Buffer).
 */
export function clipHash(script, inputs = {}) {
  const digests = Object.fromEntries(Object.entries(inputs).map(([name, content]) => [name, sha256(content)]))
  // The status (draft, ready) says whether a person has looked at the clip. It does not change the video, so it is not part of the hash.
  const { status: _status, ...content } = script
  return sha256(canonical({ renderer: RENDERER_VERSION, encoding: ENCODING, script: content, inputs: digests })).slice(0, 32)
}

/** Names of the input files of a script, relative to frontend/. A missing file is not an error here: it is hashed as absent. */
export const inputNames = script => [...assetsOf(script).map(f => `help/videos/assets/${f}`), ...(script.sources ?? []), ...seedPaths(script), ...SEED_FILES].sort()

export function readInputs(script, root = frontendDir) {
  const out = {}
  for (const name of inputNames(script)) out[name] = existsSync(join(root, name)) ? readFileSync(join(root, name)) : '(missing)'
  return out
}

/** All scripts of a directory: `{ file, script, problems }`, sorted by file name. Never throws on a bad file. */
export function loadScripts(dir = videosDir) {
  if (!existsSync(dir)) return []
  return readdirSync(dir).filter(f => f.endsWith('.clip.json')).sort().map(file => {
    try {
      const script = JSON.parse(readFileSync(join(dir, file), 'utf8'))
      return { file, script, problems: validateScript(script, file) }
    } catch (e) { return { file, script: null, problems: [`not valid JSON: ${e.message}`] } }
  })
}

/** "missing": nothing rendered yet; "stale": script or inputs changed since; "unchanged": the files match the hash. */
export function stateOf(meta, hash, filesExist) {
  if (!meta || !filesExist) return 'missing'
  return meta.hash === hash ? 'unchanged' : 'stale'
}
