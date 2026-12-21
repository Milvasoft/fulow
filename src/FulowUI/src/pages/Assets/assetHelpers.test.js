import { describe, expect, it } from 'vitest'
import { assetCounts, assetPath, filterAssets, lineageFlow, runStatusTone } from './assetHelpers'

const assets = [
  { key: 'dwh.orders', stale: false, lastMaterialization: { workflowName: 'Load orders' }, producers: [{ workflowName: 'Load orders' }] },
  { key: 'mart.daily_sales', stale: true, lastMaterialization: { workflowName: 'Build mart' }, producers: [{ workflowName: 'Build mart' }] },
  { key: 'raw.orders', stale: false, lastMaterialization: null, producers: [] },
]

describe('filterAssets', () => {
  it('finds assets by key or by the workflow that writes them', () => {
    expect(filterAssets(assets, { search: 'ORDERS' }).map(a => a.key)).toEqual(['dwh.orders', 'raw.orders'])
    expect(filterAssets(assets, { search: 'mart' }).map(a => a.key)).toEqual(['mart.daily_sales'])
    expect(filterAssets(assets, { search: 'build' }).map(a => a.key)).toEqual(['mart.daily_sales'])
  })

  it('keeps only stale assets when asked', () => {
    expect(filterAssets(assets, { staleOnly: true }).map(a => a.key)).toEqual(['mart.daily_sales'])
    expect(filterAssets(assets).length).toBe(3)
  })
})

describe('assetCounts', () => {
  it('counts stale and never materialized assets', () => {
    expect(assetCounts(assets)).toEqual({ total: 3, stale: 1, never: 1 })
    expect(assetCounts(null)).toEqual({ total: 0, stale: 0, never: 0 })
  })
})

describe('runStatusTone', () => {
  it('maps run states to tones', () => {
    expect(runStatusTone('Completed')).toBe('success')
    expect(runStatusTone('Failed')).toBe('danger')
    expect(runStatusTone('PartiallyCompleted')).toBe('warning')
    expect(runStatusTone('Running')).toBe('active')
    expect(runStatusTone(null)).toBeNull()
  })
})

describe('assetPath', () => {
  it('encodes the key', () => {
    expect(assetPath('dwh.mart.daily_sales')).toBe('/assets/detail?key=dwh.mart.daily_sales')
    expect(assetPath('a b')).toBe('/assets/detail?key=a%20b')
  })
})

describe('lineageFlow', () => {
  const graph = {
    nodes: [
      { id: 'asset:raw.orders', type: 'asset', assetKey: 'raw.orders' },
      { id: 'asset:dwh.orders', type: 'asset', assetKey: 'dwh.orders', stale: true },
      { id: 'step:w:s', type: 'step', stepKey: 'load' },
    ],
    edges: [
      { source: 'asset:raw.orders', target: 'step:w:s', kind: 'reads' },
      { source: 'step:w:s', target: 'asset:dwh.orders', kind: 'writes' },
      { source: 'step:w:s', target: 'asset:gone', kind: 'writes' },
    ],
  }

  it('lays the graph out left to right, upstream first', () => {
    const { nodes } = lineageFlow(graph)
    const x = Object.fromEntries(nodes.map(n => [n.id, n.position.x]))

    expect(x['asset:raw.orders']).toBeLessThan(x['step:w:s'])
    expect(x['step:w:s']).toBeLessThan(x['asset:dwh.orders'])
    expect(nodes.map(n => n.type)).toEqual(['asset', 'asset', 'step'])
  })

  it('drops edges to unknown nodes, marks the focus and animates writes into stale assets', () => {
    const { nodes, edges } = lineageFlow(graph, 'dwh.orders')

    expect(edges).toHaveLength(2)
    expect(edges.find(e => e.target === 'asset:dwh.orders').animated).toBe(true)
    expect(edges.find(e => e.target === 'step:w:s').animated).toBe(false)
    expect(nodes.find(n => n.id === 'asset:dwh.orders').data.focused).toBe(true)
    expect(nodes.find(n => n.id === 'asset:raw.orders').data.focused).toBe(false)
  })

  it('copes with no graph', () => {
    expect(lineageFlow(null)).toEqual({ nodes: [], edges: [] })
  })
})
