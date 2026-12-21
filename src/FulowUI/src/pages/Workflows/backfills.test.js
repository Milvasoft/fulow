import { describe, expect, it } from 'vitest'
import { backfillActions, backfillProgress, backfillTone, validateBackfill } from './backfills'

describe('backfills', () => {
  it('counts ended slots as progress', () => {
    expect(backfillProgress({ totalSlots: 10, succeeded: 3, failed: 1, cancelled: 1, active: 2 })).toBe(0.5)
    expect(backfillProgress({ totalSlots: 0 })).toBe(0)
    expect(backfillProgress(null)).toBe(0)
  })

  it('offers the actions that fit the status', () => {
    expect(backfillActions({ status: 0, failed: 0 })).toEqual(['pause', 'cancel'])
    expect(backfillActions({ status: 1, failed: 2 })).toEqual(['resume', 'cancel', 'retryFailed'])
    expect(backfillActions({ status: 2, failed: 1 })).toEqual(['retryFailed'])
    expect(backfillActions({ status: 3, failed: 4 })).toEqual([])
  })

  it('tones a completed backfill with failures as a warning', () => {
    expect(backfillTone({ status: 2, failed: 0 })).toBe('good')
    expect(backfillTone({ status: 2, failed: 1 })).toBe('warn')
    expect(backfillTone({ status: 4 })).toBe('bad')
  })

  it('checks the form', () => {
    const ok = { from: '2026-01-01T00:00:00Z', to: '2026-01-31T00:00:00Z', cronExpression: '', hasSchedule: true, maxParallel: 2 }
    expect(validateBackfill(ok)).toBeNull()
    expect(validateBackfill({ ...ok, from: null })).toBe('period')
    expect(validateBackfill({ ...ok, to: '2025-12-01T00:00:00Z' })).toBe('order')
    expect(validateBackfill({ ...ok, hasSchedule: false })).toBe('schedule')
    expect(validateBackfill({ ...ok, hasSchedule: false, cronExpression: '0 0 2 * * *' })).toBeNull()
    expect(validateBackfill({ ...ok, maxParallel: 0 })).toBe('parallel')
    expect(validateBackfill({ ...ok, maxParallel: 21 })).toBe('parallel')
  })
})
