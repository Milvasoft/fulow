/** The data assets a step declares: { reads: [...], writes: [...] }, null when it declares none. */

export const MAX_STEP_ASSETS = 20

const clean = (list) => [...new Set((Array.isArray(list) ? list : []).map(k => (typeof k === 'string' ? k.trim() : '')).filter(Boolean))]

/** The assets as the API keeps them: empty lists dropped, null when nothing is left. */
export function normalizeStepAssets(assets) {
  if (!assets || typeof assets !== 'object') return null

  const reads = clean(assets.reads)
  const writes = clean(assets.writes)

  if (reads.length === 0 && writes.length === 0) return null

  return { ...(reads.length ? { reads } : {}), ...(writes.length ? { writes } : {}) }
}

/** The assets with one list replaced. */
export const stepAssetsWith = (assets, list, keys) => normalizeStepAssets({ ...(assets ?? {}), [list]: keys ?? [] })
