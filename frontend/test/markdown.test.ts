import assert from 'node:assert/strict'
import { test } from 'node:test'
import { parseInline, parseMarkdown, plainText, references, safeHref, safeImage } from '../src/help/markdown.ts'

test('headings, paragraphs, lists and quotes', () => {
  const b = parseMarkdown('## Titel\n\nErster Satz\nzweite Zeile.\n\n1. Eins\n2. Zwei\n   weiter\n\n- a\n- b\n\n> Tipp: kurz\n\n#### tief')
  assert.deepEqual(b.map(x => x.t), ['h', 'p', 'ol', 'ul', 'quote', 'h'])
  assert.equal(plainText('Erster Satz\nzweite Zeile.'), 'Erster Satz zweite Zeile.')
  assert.deepEqual((b[2] as { items: unknown[] }).items.length, 2)
  assert.equal((b[5] as { level: number }).level, 3)
})

test('inline formatting', () => {
  assert.deepEqual(parseInline('a **fett** und *schief* und `code`').map(n => n.t), ['text', 'strong', 'text', 'em', 'text', 'code'])
  assert.deepEqual(parseInline('2 * 3 und a*b'), [{ t: 'text', v: '2 * 3 und a*b' }])
  assert.deepEqual(parseInline('\\*kein Stern\\*'), [{ t: 'text', v: '*kein Stern*' }])
})

test('raw HTML stays text', () => {
  const b = parseMarkdown('<script>alert(1)</script>\n\n<img src=x onerror=alert(1)>\n\n<b>fett</b>')
  assert.equal(b.length, 3)
  for (const x of b) assert.ok(x.t === 'p' && x.c.every(n => n.t === 'text'))
  assert.equal(plainText('<script>alert(1)</script>'), '<script>alert(1)</script>')
})

test('only safe links are links', () => {
  for (const bad of ['javascript:alert(1)', 'JaVaScRiPt:alert(1)', ' javascript:alert(1)', 'data:text/html,x', 'vbscript:x', '//evil.example/x', 'http://example.org', '/\\evil', 'https://user:pw@example.org/', 'file:///etc/passwd', 'java\nscript:x', '/x"onclick="y'])
    assert.equal(safeHref(bad), null, bad)
  for (const good of ['/mitglieder', '/hilfe/start', 'https://example.org/a?b=1'])
    assert.equal(safeHref(good), good)
  const n = parseInline('[Klick](javascript:alert) und [Hallo](https://example.org)')
  assert.deepEqual(n.map(x => x.t), ['text', 'text', 'link'])
  assert.deepEqual(parseInline('[x](javascript:alert(1))').map(x => x.t), ['text'])
})

test('only plain relative picture files are images', () => {
  for (const bad of ['https://example.org/a.png', '../a.png', 'img/../../a.png', '/etc/a.png', 'img/a.svg', 'javascript:x.png', 'img//a.png', 'a.png?x=1'])
    assert.equal(safeImage(bad), null, bad)
  assert.equal(safeImage('img/mitglieder.webp'), 'img/mitglieder.webp')
  assert.deepEqual(parseInline('![Liste der Mitglieder](img/a.webp)'), [{ t: 'img', alt: 'Liste der Mitglieder', src: 'img/a.webp' }])
  assert.deepEqual(parseInline('![x](https://example.org/a.png)'), [{ t: 'text', v: 'x' }])
})

test('references lists images and links', () => {
  const r = references('1. Siehe [Start](/hilfe/start) und ![Bild](img/a.png).')
  assert.deepEqual(r, { images: [{ alt: 'Bild', src: 'img/a.png' }], links: ['/hilfe/start'] })
})
