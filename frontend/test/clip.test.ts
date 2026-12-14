import assert from 'node:assert/strict'
import { test } from 'node:test'
import { createHash } from 'node:crypto'
import { checkClips, checkShippedClips } from '../scripts/check-help.ts'
import { canonical, clock, cuesOf, durationOf, lengthProblems, parseVtt, stepMillis, timestamp, toVtt, validateScript, wrap, type ClipScript } from '../src/help/clip.ts'
import { clipHash, inputNames, stateOf } from '../help/tools/clips.mjs'

const script = (over: Partial<ClipScript> = {}): ClipScript => ({
  id: 'beispiel', title: 'Beispiel', article: 'belege', status: 'ready', login: 'kassier', start: '/belege',
  steps: [{ say: 'Erster Schritt.' }, { say: 'Zweiter Schritt, mit Umlauten: Ä ö ü ß.', do: 'click', role: 'button', name: 'Speichern' }], ...over,
})

test('the subtitle is the step: one cue per step, back to back, readable', () => {
  const s = script()
  const cues = cuesOf(s)
  assert.equal(cues.length, 2)
  assert.equal(cues[0].start, 0)
  assert.equal(cues[0].end, cues[1].start)
  assert.equal(cues[1].text, 'Zweiter Schritt, mit Umlauten: Ä ö ü ß.')
  assert.equal(durationOf(s), cues[1].end)
  // At least 3 s, and longer for long text (14 characters a second plus a second to find it).
  assert.equal(stepMillis({ say: 'Kurz.' }), 3000)
  assert.equal(stepMillis({ say: 'x'.repeat(140) }), 10900)
  assert.equal(stepMillis({ say: 'Kurz.', hold: 1.5 }), 4500)
})

test('WebVTT: header, numbered cues, exact timestamps, wrapped lines, escaped markup', () => {
  const vtt = toVtt({ steps: [{ say: 'Klicke auf <Speichern> & weiter.' }, { say: 'Ein langer Satz, der umbrechen muss, weil er zu lang ist.', hold: 1 }] })
  const lines = vtt.split('\n')
  assert.equal(lines[0], 'WEBVTT')
  assert.equal(lines[1], 'Language: de')
  assert.equal(lines[3], '1')
  assert.equal(lines[4], '00:00:00.000 --> 00:00:03.200')
  assert.equal(lines[5], 'Klicke auf &lt;Speichern&gt; &amp; weiter.')
  assert.match(vtt, /\n2\n00:00:03\.200 --> 00:00:09\.200\nEin langer Satz, der umbrechen muss, weil\ner zu lang ist\.\n/)
  assert.ok(vtt.endsWith('\n') && !vtt.endsWith('\n\n'))
  assert.equal(toVtt(script()), toVtt(script()), 'the same script gives the same bytes')
})

test('timestamps and wrapping', () => {
  assert.equal(timestamp(0), '00:00:00.000')
  assert.equal(timestamp(3_723_456), '01:02:03.456')
  assert.equal(clock(85_000), '1:25')
  assert.equal(wrap('kurz'), 'kurz')
  assert.equal(wrap('Superkalifragilistischexpialigetisch'.repeat(2)), 'Superkalifragilistischexpialigetisch'.repeat(2))
  assert.deepEqual(wrap('aaaa bbbb cccc dddd eeee', 10).split('\n'), ['aaaa bbbb', 'cccc dddd', 'eeee'])
})

test('the transcript reads the same cues back from the subtitle file', () => {
  const s = script({ steps: [{ say: 'Eins & <zwei>.' }, { say: 'Ein langer Satz, der mehr als zweiundvierzig Zeichen hat und umbrechen muss.', hold: 2 }] })
  const back = parseVtt(toVtt(s))
  assert.deepEqual(back.map(c => [c.start, c.end]), cuesOf(s).map(c => [c.start, c.end]))
  assert.equal(back[0].text, 'Eins & <zwei>.')
  assert.equal(back[1].text, cuesOf(s)[1].text)
  assert.deepEqual(parseVtt('WEBVTT\n\nNOTE x\n\n00:01.500 --> 00:02.000\nkurz\n\ngarbage'), [{ start: 1500, end: 2000, text: 'kurz' }])
})

test('the hash changes with anything that changes the clip and with nothing else', () => {
  const inputs = { 'help/videos/seed/eigene.sql': 'INSERT 1', 'src/pages/Receipts.tsx': Buffer.from('a') }
  const base = clipHash(script(), inputs)
  assert.match(base, /^[0-9a-f]{32}$/)
  assert.equal(clipHash(script(), inputs), base, 'deterministic')
  assert.equal(clipHash(Object.fromEntries(Object.entries(script()).reverse()) as ClipScript, inputs), base, 'key order does not matter')
  assert.notEqual(clipHash(script({ title: 'Anders' }), inputs), base, 'script')
  assert.notEqual(clipHash(script({ steps: [{ say: 'Anderer Text.' }] }), inputs), base, 'a subtitle')
  assert.notEqual(clipHash(script(), { ...inputs, 'src/pages/Receipts.tsx': Buffer.from('b') }), base, 'a source file of the page')
  assert.notEqual(clipHash(script(), { ...inputs, 'help/videos/seed/eigene.sql': 'INSERT 2' }), base, 'seed data')
  assert.notEqual(clipHash(script(), { ...inputs, extra: 'x' }), base, 'a new input')
})

test('only the changed clip is stale: another clip keeps its hash', () => {
  const a = script({ id: 'a' }), b = script({ id: 'b', title: 'B' })
  const inputs = { 'src/pages/Receipts.tsx': 'v1' }
  const rendered = { a: { hash: clipHash(a, inputs) }, b: { hash: clipHash(b, inputs) } }
  const nowInputs = { 'src/pages/Receipts.tsx': 'v2' }
  // The page used by `a` changed; `b` shows another page and lists other sources.
  const stateA = stateOf(rendered.a, clipHash(a, nowInputs), true), stateB = stateOf(rendered.b, clipHash(b, inputs), true)
  assert.equal(stateA, 'stale')
  assert.equal(stateB, 'unchanged')
  assert.equal(stateOf(null, 'x', false), 'missing')
  assert.equal(stateOf(rendered.a, rendered.a.hash, false), 'missing', 'a file is gone')
})

test('the inputs of a script: its uploads, its sources and the seed', () => {
  const names = inputNames(script({ sources: ['src/pages/Receipts.tsx'], seed: ['eigene.sql'], steps: [{ say: 'x', do: 'upload', file: 'beleg.png' }] }))
  assert.ok(names.includes('help/videos/assets/beleg.png') && names.includes('src/pages/Receipts.tsx') && names.includes('help/videos/seed/eigene.sql') && names.includes('help/tools/seed.sql'))
  assert.ok(!inputNames(script()).includes('help/videos/seed/eigene.sql'), 'the data of another clip is not an input')
})

test('canonical text sorts keys', () => assert.equal(canonical({ b: 1, a: [{ d: 1, c: 2 }] }), '{"a":[{"c":2,"d":1}],"b":1}'))

test('a script with problems is described in sentences', () => {
  assert.deepEqual(validateScript(script(), 'beispiel.clip.json'), [])
  assert.match(validateScript(script(), 'anders.clip.json')[0], /must be called beispiel\.clip\.json/)
  const long = validateScript(script({ steps: [{ say: 'x'.repeat(151) }] }))
  assert.match(long[0], /151 characters; at most 150/)
  assert.match(validateScript({ ...script(), steps: [{ say: '' }] })[0], /subtitle is missing/)
  assert.match(validateScript({ ...script(), steps: [{ say: 'a', do: 'click', role: 'button' }] })[0], /name/)
  assert.match(validateScript({ ...script(), steps: [{ say: 'a', do: 'fly' }] })[0], /do: one of/)
  assert.match(validateScript({ ...script(), steps: [{ say: 'a', color: 'red' }] })[0], /unknown entry "color"/)
  assert.match(validateScript({ ...script(), status: 'done' })[0], /status/)
  assert.match(validateScript({ ...script(), start: 'belege' })[0], /start/)
  assert.match(validateScript({ ...script(), sources: ['../etc/passwd'] })[0], /sources/)
  assert.match(validateScript({ ...script(), viewport: { width: 1281, height: 720 } })[0], /viewport/)
  assert.match(validateScript(null)[0], /not a JSON object/)
})

test('a clip is one task of about one to two minutes', () => {
  assert.match(lengthProblems({ steps: [{ say: 'Kurz.' }] })[0], /too short/)
  assert.match(lengthProblems({ steps: Array.from({ length: 30 }, () => ({ say: 'x'.repeat(100) })) })[0], /split it/)
  assert.deepEqual(lengthProblems({ steps: Array.from({ length: 10 }, () => ({ say: 'x'.repeat(100) })) }), [])
})

const clipInput = (script: unknown, name = 'beispiel.clip.json', assets: string[] = [], exists = () => true) => ({ files: { [name]: JSON.stringify(script) }, assets, exists })
const long = (over: Partial<ClipScript> = {}) => script({ steps: Array.from({ length: 8 }, (_, i) => ({ say: `Schritt ${i} mit etwas Text, damit der Schritt lang genug ist.` })), ...over })

test('check:help: a clip must point to an existing article', () => {
  assert.deepEqual(checkClips(clipInput(long()), ['belege']), [])
  const e = checkClips(clipInput(long()), ['mitglieder'])
  assert.equal(e.length, 1)
  assert.match(e[0], /article "belege" does not exist/)
})

test('check:help: sources, uploads, duplicates and positions', () => {
  const upload = long({ steps: [{ say: 'x'.repeat(100), do: 'upload', file: 'a.png' }, ...long().steps] })
  assert.match(checkClips(clipInput(upload), ['belege'])[0], /a\.png is not in help\/videos\/assets/)
  assert.deepEqual(checkClips(clipInput(upload, 'beispiel.clip.json', ['a.png']), ['belege']), [])
  assert.match(checkClips(clipInput(long({ sources: ['src/gone.tsx'] }), 'beispiel.clip.json', [], () => false), ['belege'])[0], /source file src\/gone\.tsx does not exist/)
  const two = { files: { 'a.clip.json': JSON.stringify(long({ id: 'a', playlist: 'einfuehrung', order: 1 })), 'b.clip.json': JSON.stringify(long({ id: 'b', playlist: 'einfuehrung', order: 1 })) }, assets: [], exists: () => true }
  assert.match(checkClips(clipInput(long({ seed: ['gone.sql'] }), 'beispiel.clip.json', [], () => false), ['belege'])[0], /seed file gone\.sql is not in help\/videos\/seed/)
  assert.match(checkClips(two, ['belege'])[0], /position 1 in the playlist einfuehrung/)
  assert.match(checkClips({ ...two, files: { 'x.clip.json': 'nope' } }, ['belege'])[0], /not valid JSON/)
})

test('check:help: a draft may be short, a clip that is meant to be rendered may not', () => {
  assert.deepEqual(checkClips(clipInput(script({ status: 'draft' })), ['belege']), [])
  assert.match(checkClips(clipInput(script()), ['belege'])[0], /too short/)
})

test('zoom and prepare: optional, and checked when given', () => {
  assert.deepEqual(validateScript(script({ zoom: 480 })), [])
  assert.match(validateScript(script({ zoom: 100 })).join(' '), /zoom/)
  assert.match(validateScript(script({ zoom: 1.5 as number })).join(' '), /zoom/)
  const prepare = [{ login: 'kassier', steps: [{ do: 'goto' as const, path: '/mein-bereich' }, { do: 'click' as const, name: 'Verknüpfung anfragen' }, { do: 'see' as const, text: 'Anfrage' }] }]
  assert.deepEqual(validateScript(script({ prepare })), [])
  assert.match(validateScript(script({ prepare: [{ login: 'kassier', steps: [{ do: 'goto', path: 'https://example.org' }] }] })).join(' '), /prepare/)
  assert.match(validateScript(script({ prepare: [{ login: 'x y', steps: [] }] })).join(' '), /prepare/)
})

test('the status does not change the hash: marking a clip as looked at does not render it again', () => {
  assert.equal(clipHash(script({ status: 'draft' })), clipHash(script({ status: 'ready' })))
  assert.notEqual(clipHash(script()), clipHash(script({ title: 'Anders' })))
})

const sha = (b: Buffer) => createHash('sha256').update(b).digest('hex')
/** A shipped set for the script `beispiel`, with right checksums. */
const shipped = (over: Record<string, Buffer | null> = {}) => {
  const files: Record<string, Buffer> = {
    'beispiel.mp4': Buffer.from('video'), 'beispiel.vtt': Buffer.from('WEBVTT\n'),
    'beispiel.json': Buffer.from(JSON.stringify({ id: 'beispiel', article: 'belege', hash: 'a'.repeat(32), duration: 60 })),
  }
  files['SHA256SUMS'] = Buffer.from(Object.entries(files).map(([n, b]) => `${sha(b)}  ${n}`).join('\n') + '\n')
  for (const [n, b] of Object.entries(over)) if (b) files[n] = b; else delete files[n]
  return files
}

test('shipped clips: a complete set with matching checksums passes', () => {
  assert.deepEqual(checkShippedClips(shipped(), [script()], ['belege']), [])
})

test('shipped clips: a missing file, a wrong checksum, a wrong id, a stray file are errors', () => {
  assert.match(checkShippedClips(shipped({ 'beispiel.vtt': null }), [script()], ['belege'])[0], /beispiel\.vtt is missing/)
  assert.match(checkShippedClips({ ...shipped(), 'beispiel.mp4': Buffer.from('other') }, [script()], ['belege'])[0], /does not match its checksum/)
  const wrongId = shipped(); wrongId['beispiel.json'] = Buffer.from(JSON.stringify({ id: 'anders', article: 'belege', hash: 'a'.repeat(32), duration: 60 }))
  assert.ok(checkShippedClips(wrongId, [script()], ['belege']).some(e => /the app expects "beispiel"/.test(e)))
  assert.match(checkShippedClips({ ...shipped(), 'old.mp4': Buffer.from('x') }, [script()], ['belege'])[0], /old\.mp4 belongs to no clip script/)
  assert.match(checkShippedClips(shipped({ SHA256SUMS: null }), [script()], ['belege'])[0], /SHA256SUMS is missing/)
  assert.ok(checkShippedClips(shipped(), [script()], ['mitglieder']).some(e => /not a help article/.test(e)))
})
