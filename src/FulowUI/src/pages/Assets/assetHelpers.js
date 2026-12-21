/** Helpers for the Assets page: the list's filters, run states and the lineage graph's layout. */

import { autoLayout } from '../Workflows/WorkflowBuilder/autoLayout'

export const ASSET_NODE_WIDTH = 230
export const STEP_NODE_WIDTH = 210
const ASSET_NODE_HEIGHT = 74
const STEP_NODE_HEIGHT = 62

/** The tone of a run's status (Completed, Failed ...) for a status cell; null when there is no run. */
export function runStatusTone(status) {
  switch (status) {
    case 'Completed': return 'success'
    case 'Failed': return 'danger'
    case 'PartiallyCompleted': return 'warning'
    case 'Running':
    case 'Pending': return 'active'
    case 'Cancelled': return 'idle'
    default: return status ? 'idle' : null
  }
}

/** The icon of a run's status. */
export const runStatusIcon = (status) => ({
  Completed: 'check_circle',
  Failed: 'error',
  PartiallyCompleted: 'warning',
  Running: 'progress_activity',
  Pending: 'schedule',
  Cancelled: 'block',
}[status] ?? 'help')

/** The assets that match the search (key or a producing workflow's name) and, with staleOnly, are stale. */
export function filterAssets(assets, { search = '', staleOnly = false } = {}) {
  const term = search.trim().toLowerCase()

  return (assets ?? []).filter(asset => {
    if (staleOnly && !asset.stale) return false
    if (!term) return true

    return asset.key.toLowerCase().includes(term)
      || (asset.producers ?? []).some(p => p.workflowName?.toLowerCase().includes(term))
      || (asset.lastMaterialization?.workflowName ?? '').toLowerCase().includes(term)
  })
}

/** How many of the assets are stale and how many were never materialized. */
export function assetCounts(assets) {
  const list = assets ?? []

  return {
    total: list.length,
    stale: list.filter(a => a.stale).length,
    never: list.filter(a => !a.lastMaterialization).length,
  }
}

/**
 * The link of an asset's page. The key goes in the query: a path that ends in `dwh.orders` reads as a file to the
 * server, which then answers a reload or a shared link with 404 instead of the page.
 */
export const assetPath = (key) => `/assets/detail?key=${encodeURIComponent(key)}`

/**
 * The lineage graph as React Flow nodes and edges, laid out left to right: an asset flows into the steps that read it,
 * a step into the assets it writes.
 *
 * @param {{ nodes: object[], edges: { source: string, target: string, kind: string }[] }} graph The API's lineage.
 * @param {string} [focus] The asset the page is about: its node is marked.
 */
export function lineageFlow(graph, focus = null) {
  const nodes = graph?.nodes ?? []
  const ids = new Set(nodes.map(n => n.id))
  const edges = (graph?.edges ?? []).filter(e => ids.has(e.source) && ids.has(e.target))

  const positions = autoLayout(
    nodes.map((n, i) => ({
      id: n.id,
      order: i,
      width: n.type === 'asset' ? ASSET_NODE_WIDTH : STEP_NODE_WIDTH,
      height: n.type === 'asset' ? ASSET_NODE_HEIGHT : STEP_NODE_HEIGHT,
    })),
    edges.map(e => ({ sourceStepId: e.source, targetStepId: e.target })),
  )

  return {
    nodes: nodes.map(n => ({
      id: n.id,
      type: n.type === 'asset' ? 'asset' : 'step',
      position: positions.get(n.id) ?? { x: 0, y: 0 },
      data: { ...n, focused: n.type === 'asset' && n.assetKey === focus },
      draggable: false,
      connectable: false,
    })),
    edges: edges.map(e => ({
      id: `${e.source}->${e.target}`,
      source: e.source,
      target: e.target,
      className: `ast-edge ast-edge--${e.kind}`,
      // An edge into a stale asset is the one to look at.
      animated: e.kind === 'writes' && nodes.find(n => n.id === e.target)?.stale === true,
    })),
  }
}
