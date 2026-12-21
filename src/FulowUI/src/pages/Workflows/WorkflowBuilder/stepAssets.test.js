import { describe, expect, it } from 'vitest'
import { assetKeyPart, normalizeStepAssets, stepAssetsWith, suggestedWriteAsset } from './stepAssets'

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

  it('makes asset key parts like the worker does', () => {
    expect(assetKeyPart('Sales BI')).toBe('sales_bi')
    expect(assetKeyPart('Satış Raporu')).toBe('satis_raporu')
    expect(assetKeyPart('  Finance / 2026 (EU) ')).toBe('finance_2026_eu')
    expect(assetKeyPart('my-model_v2')).toBe('my-model_v2')
  })

  it('suggests the Power BI model a refresh step writes', () => {
    expect(suggestedWriteAsset('PowerBiDatasetRefreshJob', '{ "Workspace": "Sales BI", "Dataset": "Sales Model" }')).toBe('powerbi.sales_bi.sales_model')
    expect(suggestedWriteAsset('PowerBiDataflowRefreshJob', '{ "workspace": "Sales BI", "dataflow": "Staging" }')).toBe('powerbi.sales_bi.staging')
    expect(suggestedWriteAsset('PowerBiDatasetRefreshJob', '{ "Workspace": "Sales BI", "Dataset": "" }')).toBeNull()
    expect(suggestedWriteAsset('PowerBiDatasetRefreshJob', '{ "Workspace": "{{ input.ws }}", "Dataset": "M" }')).toBeNull()
    expect(suggestedWriteAsset('SqlExecutionJob', '{ "Workspace": "a", "Dataset": "b" }')).toBeNull()
    expect(suggestedWriteAsset('PowerBiDatasetRefreshJob', 'not json')).toBeNull()
  })
})
