export type AppConfig = { clubName: string; authority: string; clientId: string }

let config: AppConfig | null = null

/** Runtime config from /config.json, so the same image serves any club. */
export async function loadConfig(): Promise<AppConfig> {
  if (!config) config = (await (await fetch('/config.json')).json()) as AppConfig
  return config
}

export const getConfig = () => {
  if (!config) throw new Error('config not loaded')
  return config
}
