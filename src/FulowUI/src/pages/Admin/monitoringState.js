/*
 * What the monitoring page concludes from its answers. Kept apart from the page so the rules can be tested:
 * a page that says "healthy" while the broker is down is worse than no page.
 */

/** The API sends ordinals, and the same number means something else for the system and for a queue. */
const SYSTEM_HEALTH = { 0: 'Healthy', 1: 'Warning', 2: 'Critical', 3: 'Degraded' }
const QUEUE_HEALTH = { 0: 'Healthy', 1: 'Warning', 2: 'Critical', 3: 'Unavailable' }

export const systemHealth = (value) => SYSTEM_HEALTH[value] ?? value ?? 'Unknown'
export const queueHealth = (value) => QUEUE_HEALTH[value] ?? value ?? 'Unknown'

/**
 * A queue with work and nobody to take it. Queues in PostgreSQL do not count: workers fetch from them without
 * attaching, so they always report no consumer. A run nobody takes shows there as a long wait.
 */
export const isStarved = (queue) => queue.transport !== 'Postgres' && queue.messageCount > 0 && queue.consumerCount === 0

/** Waiting longer than this with nothing holding a run back means that nobody takes it. */
const LONG_WAIT_MS = 10 * 60 * 1000
/** Percent of the disk or of the database connections from which running out is near. */
const NEARLY_FULL = 90

/** A .NET TimeSpan ("00:00:00.0123") or a number, as milliseconds. */
export function toMs(duration) {
  if (duration == null || duration === '') return null
  if (typeof duration === 'number') return duration

  const parts = String(duration).split(':').map(Number)
  const ms = parts.length === 3 ? (parts[0] * 3600 + parts[1] * 60 + parts[2]) * 1000 : parts[0]

  return Number.isFinite(ms) ? ms : null
}

export const share = (part, whole) => (whole > 0 ? (part / whole) * 100 : 0)

/** The parts Fulow depends on, from the readiness check, and the workers. */
export function componentStates(checks = [], workers) {
  const parts = checks.map(check => ({
    key: check.name,
    state: check.status === 'Healthy' ? 'good' : check.status === 'Degraded' ? 'warn' : 'bad',
    ms: toMs(check.duration),
  }))

  if (workers) {
    parts.push({
      key: 'Workers',
      state: workers.total > 0 && workers.online === 0 ? 'bad' : workers.online < workers.total ? 'warn' : 'good',
      online: workers.online,
      total: workers.total,
    })
  }

  return parts
}

/**
 * The verdict: its tone and the most urgent reason, or no reason when all is well.
 * `severity` is 'danger' when work stops or is about to, 'warning' when someone should look.
 */
export function verdict({ health, components = [], breaker, activity, resources, now = Date.now() }) {
  if (!health) return { severity: 'idle', reason: null }

  const queues = health.queueStats ?? []
  const down = components.filter(c => c.key !== 'Workers' && c.state === 'bad')
  const workers = components.find(c => c.key === 'Workers')
  const critical = queues.filter(q => q.healthStatus === 'Critical')
  const unreachable = queues.length > 0 && queues.every(q => q.healthStatus === 'Unavailable')
  const starved = queues.filter(isStarved)
  const oldest = activity?.executions?.oldestQueuedAt
  const waited = oldest ? now - new Date(oldest).getTime() : 0
  const database = activity?.database

  const found = [
    down.length > 0 && { severity: 'danger', reason: 'componentDown', name: down[0].key },
    unreachable && { severity: 'danger', reason: 'queuesUnreachable' },
    !health.dispatcherEnabled && { severity: 'warning', reason: 'dispatcherStopped' },
    critical.length > 0 && { severity: 'danger', reason: 'queuesAtCapacity', count: critical.length },
    breaker?.healthStatus === 'Critical' && { severity: 'danger', reason: 'redisFailing' },
    workers?.state === 'bad' && { severity: 'danger', reason: 'noWorkers' },
    resources?.totalDiskGB > 0 && resources.diskUsagePercent >= NEARLY_FULL && { severity: 'warning', reason: 'diskNearlyFull' },
    database && share(database.connections, database.maxConnections) >= NEARLY_FULL && { severity: 'warning', reason: 'connectionsNearlyFull' },
    starved.length > 0 && { severity: 'warning', reason: 'queuesStarved', count: starved.length },
    waited > LONG_WAIT_MS && { severity: 'warning', reason: 'longWait', ms: waited },
    health.overallHealth === 'Critical' && { severity: 'danger', reason: null },
    ['Warning', 'Degraded'].includes(health.overallHealth) && { severity: 'warning', reason: null },
  ].filter(Boolean)

  if (found.length === 0) return { severity: 'success', reason: null }

  const first = found.find(f => f.severity === 'danger') ?? found[0]

  // A stopped dispatcher is said first unless a part is down: it explains the full queues below it.
  const stopped = found.find(f => f.reason === 'dispatcherStopped')
  const said = stopped && !['componentDown', 'queuesUnreachable'].includes(first.reason) ? { ...stopped, severity: first.severity } : first

  return said
}

/** What waits for a person, each with the page that settles it. Only what is there. */
export function attentionItems(activity) {
  if (!activity) return []

  const failing = activity.triggers?.failingTriggers ?? []

  return [
    { key: 'failures', count: activity.executions?.unresolvedFailures, tone: 'warn', icon: 'error', to: '/failed-executions' },
    {
      key: 'triggers',
      count: activity.triggers?.failing,
      tone: 'warn',
      icon: 'bolt',
      to: failing.length === 1 ? `/workflows/${failing[0].workflowId}` : '/workflows',
      detail: failing.map(f => f.name).filter(Boolean).join(', '),
    },
    { key: 'gitSync', count: activity.gitSync?.failing, tone: 'warn', icon: 'sync_problem', to: '/settings/git-sync' },
    { key: 'auditForwarders', count: activity.auditForwarders?.failing, tone: 'warn', icon: 'forward_to_inbox', to: '/settings/audit-forwarding' },
    { key: 'approvals', count: activity.workflows?.waitingApprovals, tone: 'plain', icon: 'how_to_reg', to: '/approvals' },
    { key: 'held', count: activity.executions?.held, tone: 'plain', icon: 'hourglass_top', to: '/settings/limits' },
  ].filter(item => item.count > 0)
}
