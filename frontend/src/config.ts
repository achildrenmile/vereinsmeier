/** Colour tokens a club may override; each maps to the CSS variable of the same name (`--brand`, ...). */
export type ColorToken = 'brand' | 'brandInk' | 'brandDark' | 'accent' | 'accentInk' | 'bg' | 'card' | 'ink' | 'muted' | 'line'

export type Branding = {
  /** Path to the logo (square, PNG or JPEG; 1024 px recommended), shown left of the club name; decorative. Same origin. */
  logo?: string
  /** Path to the emblem (PNG or JPEG, tall and narrow, e.g. 3:5), shown right of the club name; decorative. */
  emblem?: string
  /** Path to the favicon; defaults to the emblem, then the logo. */
  favicon?: string
  colors?: Partial<Record<ColorToken, string>>
  fontFamily?: string
  /** Optional extra stylesheet from the same origin, e.g. for @font-face rules. */
  stylesheet?: string
}

export type AppConfig = {
  clubName: string
  authority: string
  clientId: string
  branding?: Branding
  /** Imprint (§ 5 ECG, § 25 MedienG) and privacy information (Art. 13 GDPR). */
  imprintUrl?: string
  privacyUrl?: string
}

let config: AppConfig | null = null

/** Runtime config from /config.json, so the same image serves any club. */
export async function loadConfig(): Promise<AppConfig> {
  if (!config) {
    config = await readConfig()
    if (typeof config.clubName !== 'string') config.clubName = ''
    applyBranding(config)
  }
  return config
}

/**
 * The club directory first (`/club/config.json`: config.json, logo, favicon and fonts in one place), then the
 * `/config.json` next to index.html. Where the club directory has no config.json the web server answers with index.html.
 */
async function readConfig(): Promise<AppConfig> {
  try {
    const r = await fetch('/club/config.json')
    if (r.ok && (r.headers.get('content-type') ?? '').includes('json')) return (await r.json()) as AppConfig
  } catch { /* fall back to the older location */ }
  return (await (await fetch('/config.json')).json()) as AppConfig
}

export const getConfig = () => {
  if (!config) throw new Error('config not loaded')
  return config
}

const cssVar = (token: string) => '--' + token.replace(/[A-Z]/g, c => '-' + c.toLowerCase())
/** Only plain colour values; anything else in the config is ignored. */
const isColor = (v: string) => /^(#[0-9a-f]{3,8}|rgba?\([\d\s.,%]+\)|hsla?\([\d\s.,%deg]+\))$/i.test(v.trim())
const isLocalPath = (v: string) => v.startsWith('/') && !v.startsWith('//')

function applyBranding(c: AppConfig) {
  const root = document.documentElement
  const b = c.branding ?? {}
  for (const [token, value] of Object.entries(b.colors ?? {}))
    if (value && isColor(value)) root.style.setProperty(cssVar(token), value)
  if (b.fontFamily) root.style.setProperty('--font', b.fontFamily)

  if (b.stylesheet && isLocalPath(b.stylesheet)) {
    const link = document.createElement('link')
    link.rel = 'stylesheet'
    link.href = b.stylesheet
    document.head.appendChild(link)
  }
  const icon = b.favicon ?? b.emblem ?? b.logo
  if (icon && isLocalPath(icon)) {
    const link = document.querySelector<HTMLLinkElement>('link[rel="icon"]')
    if (link) { link.href = icon; link.removeAttribute('type') }
  }
  const brand = b.colors?.brand
  if (brand && isColor(brand)) document.querySelector('meta[name="theme-color"]')?.setAttribute('content', brand)
  document.title = c.clubName ? `${c.clubName} · Vereinsverwaltung` : 'Vereinsverwaltung'
}

/** Logo, colour and name as the web app uses them; the settings page shows them next to what PDFs and mails use. */
export const webBranding = () => {
  const c = getConfig()
  return { clubName: c.clubName, logo: logoUrl(), emblem: emblemUrl(), brand: c.branding?.colors?.brand ?? null }
}

/** The logo path, if one is configured and served from the same origin (the CSP allows no other images). */
export const logoUrl = () => {
  const logo = getConfig().branding?.logo
  return logo && isLocalPath(logo) ? logo : null
}

/** The emblem path, under the same rules as the logo. */
export const emblemUrl = () => {
  const emblem = getConfig().branding?.emblem
  return emblem && isLocalPath(emblem) ? emblem : null
}
