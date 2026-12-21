import { describe, expect, it } from 'vitest'
import { normalizeStepAssets, stepAssetsWith } from './stepAssets'

describe('step assets', () => {
  it('trims, dedupes and drops empty lists', () => {
    expect(normalizeStepAssets({ reads: [' a.b ', 'a.b', ''], writes: [] })).toEqual({ reads: ['a.b'] })
    expect(normalizeStepAssets({ reads: [], writes: [] })).toBeNull()
    expect(normalizeStepAssets(null)).toBeNull()
  })

  it('replaces one list and keeps the other', () => {
    expect(stepAssetsWith({ reads: ['raw.orders'] }, 'writes', ['dwh.orders'])).toEqual({ reads: ['raw.orders'], writes: ['dwh.orders'] })
    expect(stepAssetsWith({ writes: ['dwh.orders'] }, 'writes', undefined)).toBeNull()
  })
})
