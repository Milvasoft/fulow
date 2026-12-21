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

/** The CloudJobs worker's Power BI refresh jobs: the model or dataflow they refresh is a data asset. */
export const POWER_BI_REFRESH_JOB_TYPES = { PowerBiDatasetRefreshJob: 'Dataset', PowerBiDataflowRefreshJob: 'Dataflow' }

/**
 * One part of an asset key, as the worker makes it: "Satış Raporu" becomes "satis_raporu". Empty for
 * nothing to make one from.
 */
export function assetKeyPart(text) {
  const part = String(text ?? '').trim().replace(/ı/g, 'i').replace(/İ/g, 'I')
    .normalize('NFD').replace(/[\u0300-\u036f]/g, '')
    .toLowerCase()
    .replace(/[^a-z0-9_-]+/g, '_')
    .replace(/^_+|_+$/g, '')

  return part
}

/**
 * The asset a step writes by what it is, to offer with one click: `powerbi.<workspace>.<model>` for a
 * Power BI refresh step (the worker returns the same key as `Details.assetKey`). Null when there is none
 * or its workspace and model are not filled in yet.
 */
export function suggestedWriteAsset(jobType, inputText) {
  const field = POWER_BI_REFRESH_JOB_TYPES[jobType]

  if (!field) return null

  let data = null

  try {
    data = JSON.parse(inputText || '{}')
  } catch {
    return null
  }

  // The worker reads keys in any case.
  const read = (name) => {
    const key = Object.keys(data && typeof data === 'object' ? data : {}).find(k => k.toLowerCase() === name.toLowerCase())

    return key && typeof data[key] === 'string' ? data[key] : ''
  }
  const workspace = read('Workspace')
  const item = read(field)

  // An expression is only known when the step runs.
  if (/\{\{/.test(workspace) || /\{\{/.test(item)) return null

  const ws = assetKeyPart(workspace)
  const name = assetKeyPart(item)

  return ws && name ? `powerbi.${ws}.${name}` : null
}
