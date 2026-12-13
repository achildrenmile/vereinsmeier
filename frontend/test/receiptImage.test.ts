import assert from 'node:assert/strict'
import { test } from 'node:test'
import { isHeicHeader, renamed } from '../src/receiptImage.ts'

const header = (brand: string) => Uint8Array.from([0, 0, 0, 24, ...'ftyp'.split('').map(c => c.charCodeAt(0)), ...brand.split('').map(c => c.charCodeAt(0)), 0, 0, 0, 0])

test('HEIC is recognised by content only', () => {
  for (const brand of ['heic', 'heix', 'mif1']) assert.equal(isHeicHeader(header(brand)), true, brand)
  assert.equal(isHeicHeader(header('isom')), false)
  assert.equal(isHeicHeader(Uint8Array.from([0xff, 0xd8, 0xff, 0xe0, 0, 0, 0, 0, 0, 0, 0, 0])), false)
  assert.equal(isHeicHeader(Uint8Array.from([0, 0, 0])), false)
})

test('renamed keeps the base name', () => {
  assert.equal(renamed('IMG_0042.HEIC', '.jpg'), 'IMG_0042.jpg')
  assert.equal(renamed('a.b.heic', '.jpg'), 'a.b.jpg')
  assert.equal(renamed('', '.jpg'), 'beleg.jpg')
})
