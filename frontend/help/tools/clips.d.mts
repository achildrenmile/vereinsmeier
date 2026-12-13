import type { ClipScript } from '../../src/help/clip.ts'
export declare const frontendDir: string
export declare const videosDir: string
export declare const SEED_FILES: string[]
export declare const seedPaths: (script: ClipScript) => string[]
export declare function sha256(data: string | Uint8Array): string
export declare function clipHash(script: unknown, inputs?: Record<string, string | Uint8Array>): string
export declare function inputNames(script: ClipScript): string[]
export declare function readInputs(script: ClipScript, root?: string): Record<string, string | Uint8Array>
export declare function loadScripts(dir?: string): { file: string; script: ClipScript | null; problems: string[] }[]
export declare function stateOf(meta: { hash: string } | null, hash: string, filesExist: boolean): 'missing' | 'stale' | 'unchanged'
