// Pure helpers of the backfill dialog and list.

export const BACKFILL_STATUS = { 0: 'running', 1: 'paused', 2: 'completed', 3: 'cancelled', 4: 'failed' }
export const BACKFILL_ACTION = { pause: 0, resume: 1, cancel: 2, retryFailed: 3 }
export const MAX_PARALLEL = 20

/** Share of the slots that ended (succeeded, failed or cancelled), 0..1. */
export function backfillProgress(b) {
  if (!b?.totalSlots) return 0
  const done = (b.succeeded || 0) + (b.failed || 0) + (b.cancelled || 0)

  return Math.min(1, done / b.totalSlots)
}

/** What a user may do with a backfill now. */
export function backfillActions(b) {
  const status = BACKFILL_STATUS[b?.status]
  const actions = []

  if (status === 'running') actions.push('pause')
  if (status === 'paused') actions.push('resume')
  if (status === 'running' || status === 'paused') actions.push('cancel')
  if (status !== 'cancelled' && (b?.failed || 0) > 0) actions.push('retryFailed')

  return actions
}

/** Tone of a status badge. */
export function backfillTone(b) {
  switch (BACKFILL_STATUS[b?.status]) {
    case 'running': return 'run'
    case 'completed': return (b.failed || 0) > 0 ? 'warn' : 'good'
    case 'failed': return 'bad'
    case 'paused': return 'warn'
    default: return 'idle'
  }
}

/**
 * Checks the form; answers the key of the first problem under backfill.errors, or null.
 * from and to are ISO strings or null.
 */
export function validateBackfill({ from, to, cronExpression, hasSchedule, maxParallel }) {
  if (!from || !to) return 'period'
  if (new Date(to) < new Date(from)) return 'order'
  if (!hasSchedule && !cronExpression?.trim()) return 'schedule'
  const n = Number(maxParallel)
  if (!Number.isInteger(n) || n < 1 || n > MAX_PARALLEL) return 'parallel'

  return null
}
